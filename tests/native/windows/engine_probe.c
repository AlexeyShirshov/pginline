/* Disposable Windows port feasibility probe. Uses real pinned PostgreSQL
 * source through the upstream native archive, not the public PgInline ABI.
 * The upstream backend still changes process-global state; this executable
 * must NEVER be loaded into a consumer process. initdb is run by the test
 * setup, not by this host. No managed-runtime/isolation claim follows.
 */
#include "pglite_native.h"
#include <winsock2.h>
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CAP (1024u * 1024u)
static unsigned char input[CAP], output[CAP];
static size_t input_size, input_offset, output_size;
static int overflow;

extern char my_exec_path[];
extern volatile bool send_ready_for_query;
extern volatile bool ignore_till_sync;

static void require(bool value, const char *description)
{
    if (!value) {
        fprintf(stderr, "FAIL: %s\n", description);
        ExitProcess(1);
    }
}

static void put32(unsigned char *p, uint32_t v)
{
    p[0] = (unsigned char)(v >> 24);
    p[1] = (unsigned char)(v >> 16);
    p[2] = (unsigned char)(v >> 8);
    p[3] = (unsigned char)v;
}

static uint32_t get32(const unsigned char *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
        ((uint32_t)p[2] << 8) | p[3];
}

static ssize_t receive(void *buffer, size_t count)
{
    size_t n = input_size - input_offset;
    if (n > count) n = count;
    memcpy(buffer, input + input_offset, n);
    input_offset += n;
    return (ssize_t)n;
}

static ssize_t send_output(void *buffer, size_t count)
{
    if (count > sizeof(output) - output_size) {
        overflow = 1;
        return -1;
    }
    memcpy(output + output_size, buffer, count);
    output_size += count;
    return (ssize_t)count;
}

static void reset(size_t n)
{
    input_offset = output_size = 0;
    input_size = n;
    overflow = 0;
}

/* Return terminal protocol evidence, check full frame boundaries, and
 * extract exactly one scalar if the SQL test expects one. */
static bool response(bool startup, const char *scalar)
{
    size_t pos = 0;
    bool authentication = false, completed = false, ready = false;
    unsigned rows = 0;
    if (overflow) return false;
    while (pos < output_size) {
        if (ready || output_size - pos < 5) return false;
        uint32_t len = get32(output + pos + 1);
        if (len < 4 || len > output_size - pos - 1) return false;
        const unsigned char *body = output + pos + 5;
        size_t body_len = len - 4;
        switch (output[pos]) {
            case 'R':
                authentication = true;
                break;
            case 'E':
                fprintf(stderr, "PostgreSQL ErrorResponse:");
                for (size_t i = 0; i < body_len; ++i)
                    fputc(body[i] ? body[i] : ' ', stderr);
                fputc('\n', stderr);
                return false;
            case 'D':
                ++rows;
                if (!scalar || body_len < 6 || body[0] || body[1] != 1)
                    return false;
                uint32_t field_len = get32(body + 2);
                if (field_len != strlen(scalar) || body_len != 6u + field_len ||
                    memcmp(body + 6, scalar, field_len))
                    return false;
                break;
            case 'C':
                completed = true;
                break;
            case 'Z':
                if (body_len != 1 || body[0] != 'I') return false;
                ready = true;
                break;
        }
        pos += 1u + len;
    }
    return ready && (startup ? authentication : completed) &&
        rows == (scalar ? 1u : 0u);
}

static int startup_call(int argc, char **argv)
{
    if (pgl_native_call(pgl_backend_main, argc, argv) != 99) return 1;
    pgl_startPGlite();
    static const char parameters[] =
        "user\0postgres\0database\0postgres\0client_encoding\0UTF8\0";
    reset(8 + sizeof(parameters));
    put32(input, (uint32_t)input_size);
    put32(input + 4, 196608u);
    memcpy(input + 8, parameters, sizeof(parameters));
    if (ProcessStartupPacket(pgl_getMyProcPort(), true, true) != 0) return 2;
    pgl_sendConnData();
    pgl_pq_flush();
    return response(true, NULL) ? 0 : 3;
}

static int pump_call(int closing, char **unused)
{
    (void)unused;
    unsigned loops = 0;
    while (input_offset < input_size || pq_buffer_remaining_data() > 0) {
        if (++loops > 10000 || overflow) return 4;
        int rc = pgl_native_pump();
        if (rc == 100) {
            PostgresMainLongJmp();
            send_ready_for_query = !ignore_till_sync;
        } else if (rc != -1) {
            if (closing && rc == 99 && input_offset == input_size && !overflow)
                return 0;
            return 5;
        }
    }
    if (!closing) {
        PostgresSendReadyForQueryIfNecessary();
        pgl_pq_flush();
    }
    return overflow ? 6 : 0;
}

static void query(const char *sql, const char *scalar)
{
    size_t n = strlen(sql) + 1;
    require(n + 5 <= sizeof(input), "query length");
    reset(n + 5);
    input[0] = 'Q';
    put32(input + 1, (uint32_t)(n + 4));
    memcpy(input + 5, sql, n);
    require(pgl_native_call(pump_call, 0, NULL) == 0, "native PostgreSQL query trampoline");
    require(response(false, scalar), sql);
}

static void environment(const char *name, const char *value)
{
    require(_putenv_s(name, value) == 0, "disposable test host environment");
}

int main(int argc, char **argv)
{
    if (argc != 5 || (strcmp(argv[1], "write") && strcmp(argv[1], "read"))) {
        fprintf(stderr, "Usage: windows_engine_probe write|read absolute-postgres-path absolute-data-path expected-system-id\n");
        return 2;
    }
    bool write = !strcmp(argv[1], "write");
    require(strlen(argv[2]) < 1024, "runtime anchor length");
    /* This disposable probe deliberately retains the upstream process-state
     * semantics; the future Windows DLL must replace them first. */
    memcpy(my_exec_path, argv[2], strlen(argv[2]) + 1);
    environment("PGDATA", argv[3]);
    environment("PGUSER", "postgres");
    environment("PGDATABASE", "postgres");
    environment("TZ", "UTC");
    environment("PGTZ", "UTC");
    environment("PGCLIENTENCODING", "UTF8");
    environment("LANG", "C");
    char *args[] = {
        argv[2], "--single", "-O", "-j",
        "-c", "search_path=public",
        "-c", "exit_on_error=false",
        "-c", "log_checkpoints=false",
        "-c", "update_process_title=off",
        "-c", "max_worker_processes=0",
        "-c", "max_parallel_workers=0",
        "-c", "max_parallel_workers_per_gather=0",
        "-c", "max_parallel_maintenance_workers=0",
        "-D", argv[3], "postgres", NULL
    };
    pgl_native_setup();
    pgl_set_rw_cbs(receive, send_output);
    pgl_setPGliteActive(1);
    require(pgl_native_call(startup_call, (int)(sizeof(args)/sizeof(args[0]) - 1), args) == 0,
            "native archive startup and wire handshake");
    char pid[32];
    snprintf(pid, sizeof(pid), "%lu", (unsigned long)GetCurrentProcessId());
    query("SELECT pg_backend_pid()::text", pid);
    query("SELECT current_setting('server_version_num')", "170005");
    query("SELECT system_identifier::text FROM pg_control_system()", argv[4]);
    if (write) {
        query("CREATE TABLE native_port_probe(id int PRIMARY KEY)", NULL);
        query("INSERT INTO native_port_probe VALUES(42)", NULL);
    }
    query("SELECT id::text FROM native_port_probe", "42");
    reset(5);
    input[0] = 'X'; put32(input + 1, 4);
    require(pgl_native_call(pump_call, 1, NULL) == 0, "native archive shutdown");
    pgl_setPGliteActive(0);
    pgl_run_atexit_funcs();
    pgl_native_reset();
    puts(write ? "PASS: windows-native-archive-write" : "PASS: windows-native-archive-reopen");
    return 0;
}
