/* Experimental bridge for the native postgres-pglite engine distributed by
 * pglite-rs. The startup/transport sequence is based on the upstream example:
 * https://github.com/Midwess/pglite-rs/blob/f1bf157a857fdbf623439da804139d9c6ea37361/native/smoke.c
 * and its engine.rs. No Rust runtime is linked.
 */
#include "pginline.h"

#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/types.h>
#include <unistd.h>

/* Native engine ABI, pinned by the experimental build script. */
struct Port;
extern void pgl_native_setup(void);
extern FILE *pgl_freopen(const char *, const char *, int);
extern void pgl_set_rw_cbs(ssize_t (*)(void *, size_t), ssize_t (*)(void *, size_t));
extern int pgl_setPGliteActive(int);
extern int pgl_backend_main(int, char **);
extern int pgl_native_call(int (*)(int, char **), int, char **);
extern void pgl_startPGlite(void);
extern struct Port *pgl_getMyProcPort(void);
extern int ProcessStartupPacket(struct Port *, bool, bool);
extern void pgl_sendConnData(void);
extern void pgl_pq_flush(void);
extern ssize_t pq_buffer_remaining_data(void);
extern int pgl_native_pump(void);
extern void PostgresMainLongJmp(void);
extern void PostgresSendReadyForQueryIfNecessary(void);
extern void pgl_run_atexit_funcs(void);
extern void pgl_native_reset(void);

/* A single experimental engine for the entire process. */
static int state;
static const uint8_t *input_bytes;
static size_t input_size, input_offset;
static uint8_t *response;
static size_t response_size, response_capacity;
static int response_failed;
static char *original_cwd;
static char *backend_argv[32];

static ssize_t receive_bytes(void *buffer, size_t count)
{
    size_t available = input_size - input_offset;
    if (count > available)
        count = available;
    if (count)
        memcpy(buffer, input_bytes + input_offset, count);
    input_offset += count;
    return (ssize_t) count;
}

static ssize_t send_bytes(void *buffer, size_t count)
{
    /* Bound memory use for the proof of concept. */
    const size_t limit = 16u * 1024u * 1024u;
    if (count > limit - response_size) {
        response_failed = 1;
        return -1;
    }
    size_t required = response_size + count;
    if (required > response_capacity) {
        size_t capacity = response_capacity ? response_capacity : 4096;
        while (capacity < required)
            capacity *= 2;
        uint8_t *new_response = realloc(response, capacity);
        if (!new_response) {
            response_failed = 1;
            return -1;
        }
        response = new_response;
        response_capacity = capacity;
    }
    if (count)
        memcpy(response + response_size, buffer, count);
    response_size += count;
    return (ssize_t) count;
}

static void begin_exchange(const uint8_t *bytes, size_t size)
{
    input_bytes = bytes;
    input_size = size;
    input_offset = 0;
    response_size = 0;
    response_failed = 0;
}

static void end_exchange(void)
{
    input_bytes = NULL;
    input_size = input_offset = 0;
}

static void put_u32(uint8_t *p, uint32_t value)
{
    for (int i = 0; i < 4; ++i)
        p[i] = (uint8_t)(value >> (24 - 8 * i));
}

static int contains_message(uint8_t type)
{
    size_t pos = 0;
    while (response_size - pos >= 5) {
        const uint8_t *p = response + pos + 1;
        uint32_t n = ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16)
                   | ((uint32_t)p[2] << 8) | p[3];
        if (n < 4 || n > response_size - pos - 1)
            return 0;
        if (response[pos] == type)
            return 1;
        pos += 1 + n;
    }
    return 0;
}

static int pump(int closing)
{
    while (input_offset < input_size || pq_buffer_remaining_data() > 0) {
        int rc = pgl_native_pump();
        if (rc == 100)
            PostgresMainLongJmp();
        else if (rc != -1) {
            /* postgres-pglite returns PGLITE_EXIT_ALIVE (99) on
             * Terminate while embedding is active; the native trampoline
             * catches that exit without terminating the host process. */
            if (closing && rc == 99 && input_offset == input_size && !response_failed)
                return 0;
            fprintf(stderr, "PgInline: unexpected backend pump status %d (closing=%d)\n", rc, closing);
            return -5;
        }
        if (response_failed)
            return -6;
    }
    return 0;
}

PGINLINE_API int PGINLINE_CALL pginline_open(const char *data_dir, const char *runtime_dir)
{
    if (state || !data_dir || !runtime_dir)
        return -1;
    /* Retain argv until process exit; PostgreSQL may keep pointers. */
    state = 2;
    original_cwd = getcwd(NULL, 0);
    if (!original_cwd)
        return -2;

    size_t path_len = strlen(runtime_dir) + sizeof("/bin/postgres");
    char *program = malloc(path_len);
    if (!program)
        return -2;
    snprintf(program, path_len, "%s/bin/postgres", runtime_dir);
    const char *args[] = {
        program, "--single", "-O", "-j",
        "-c", "search_path=public",
        "-c", "exit_on_error=false",
        "-c", "log_checkpoints=false",
        "-c", "max_worker_processes=0",
        "-c", "max_parallel_workers=0",
        "-c", "max_parallel_workers_per_gather=0",
        "-c", "max_parallel_maintenance_workers=0",
        "-D", data_dir, "postgres"
    };
    int argc = (int)(sizeof(args) / sizeof(args[0]));
    for (int i = 0; i < argc; ++i) {
        backend_argv[i] = strdup(args[i]);
        if (!backend_argv[i])
            return -2;
    }
    free(program);
    backend_argv[argc] = NULL;

    if (setenv("PGDATA", data_dir, 1) || setenv("PGUSER", "postgres", 1) ||
        setenv("PGDATABASE", "postgres", 1) || setenv("TZ", "UTC", 1) ||
        setenv("PGTZ", "UTC", 1) || setenv("PGCLIENTENCODING", "UTF8", 1) ||
        setenv("LANG", "C", 1))
        return -2;

    pgl_native_setup();
    pgl_freopen("/dev/null", "r", 0);
    pgl_set_rw_cbs(receive_bytes, send_bytes);
    pgl_setPGliteActive(1);
    if (pgl_native_call(pgl_backend_main, argc, backend_argv) != 99)
        return -3;
    pgl_startPGlite();

    /* PostgreSQL protocol v3 startup packet, transported through memory. */
    static const char parameters[] =
        "user\0postgres\0database\0postgres\0client_encoding\0UTF8\0";
    uint8_t startup[8 + sizeof(parameters)];
    put_u32(startup, (uint32_t)sizeof(startup));
    put_u32(startup + 4, 196608u);
    memcpy(startup + 8, parameters, sizeof(parameters));

    begin_exchange(startup, sizeof(startup));
    int rc = ProcessStartupPacket(pgl_getMyProcPort(), true, true);
    if (rc == 0) {
        pgl_sendConnData();
        pgl_pq_flush();
    }
    end_exchange();
    if (rc || response_failed || contains_message('E') ||
        !contains_message('R') || !contains_message('Z'))
        return -4;
    state = 1;
    return 0;
}

PGINLINE_API int PGINLINE_CALL pginline_exchange(const uint8_t *input, size_t input_len,
                                                const uint8_t **output, size_t *output_len)
{
    if (state != 1 || !input || !input_len || !output || !output_len)
        return -1;

    *output = NULL;
    *output_len = 0;
    begin_exchange(input, input_len);
    int rc = pump(0);
    if (!rc) {
        PostgresSendReadyForQueryIfNecessary();
        pgl_pq_flush();
    }
    end_exchange();
    if (rc || response_failed) {
        state = 2; /* No recovery after a transport failure in this PoC. */
        return rc ? rc : -6;
    }
    *output = response;
    *output_len = response_size;
    return 0;
}

PGINLINE_API int PGINLINE_CALL pginline_close(void)
{
    if (state != 1)
        return -1;
    state = 2;
    static const uint8_t terminate[] = {'X', 0, 0, 0, 4};
    begin_exchange(terminate, sizeof(terminate));
    int rc = pump(1);
    end_exchange();
    pgl_setPGliteActive(0);
    pgl_run_atexit_funcs();
    pgl_native_reset();
    if (chdir(original_cwd) != 0 && rc == 0)
        rc = -7;
    free(original_cwd);
    original_cwd = NULL;
    free(response);
    response = NULL;
    response_capacity = response_size = 0;
    return rc;
}
