/* Experimental bridge for the native postgres-pglite engine distributed by
 * pglite-rs. The startup/transport sequence is based on the upstream example:
 * https://github.com/Midwess/pglite-rs/blob/f1bf157a857fdbf623439da804139d9c6ea37361/native/smoke.c
 * and its engine.rs. No Rust runtime is linked.
 */
#ifndef _GNU_SOURCE
# define _GNU_SOURCE 1
#endif
#include "pginline.h"
#include "host_isolation.h"
#ifdef _WIN32
#include "win_engine_loader.h"
#include <windows.h>
#endif
#include "cancel.h"
#include <errno.h>
#include "worker_thread.h"

#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/types.h>
#include <unistd.h>
#if defined(__linux__) && !defined(_WIN32)
/* S3 spawn-child prototype (Linux only; see spawn_child_start below). */
#include <dlfcn.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <signal.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <sys/syscall.h>
#include <time.h>
#endif

/* DIAGNOSTIC (S6 round 16/17 product investigation, REVERT after abort
 * localization; env-gated PGINLINE_DIAG_ABORT_TRACE=1, zero behavior
 * change when unset): lifetime-end MILESTONES ONLY on fd 2. NO signal
 * handlers here by design (recheck16): stack capture is external (gdb
 * in scripts/smoke-linux.sh) so original signal death/core semantics
 * are preserved and no unsafe work runs in a faulting handler. Gate
 * initialized exactly once via pthread_once. */
#if defined(__linux__) && !defined(_WIN32)
#include <pthread.h>

static int pgdiag_enabled = 0;
static pthread_once_t pgdiag_once = PTHREAD_ONCE_INIT;

/* The engine link wraps getenv for archive objects (--wrap=getenv,
 * host_isolation.c private environment list): a plain getenv here
 * would read ONLY that private list and miss the process env — the
 * round-22 CI break (run 51767403529: gate never fired). Mirror
 * spawn_host_getenv (defined below): weak __real_getenv resolves to
 * the real libc call in the wrapped link; unwrapped links fall back
 * to plain getenv. */
extern char *__real_getenv(const char *name) __attribute__((weak));

static const char *pgdiag_host_getenv(const char *name)
{
    return __real_getenv ? __real_getenv(name) : getenv(name);
}

static void pgdiag_read_env(void)
{
    const char *v = pgdiag_host_getenv("PGINLINE_DIAG_ABORT_TRACE");
    pgdiag_enabled = (v && strcmp(v, "1") == 0) ? 1 : 0;
    if (v) {
        /* Env present: gate decision is observable in the log. Truly
         * unset (v==NULL) stays silent, preserving zero-change normal
         * runs; script-side PGDIAG-ENV-CONFIRMED localizes a lost-env
         * break by its presence next to a missing INIT. */
        char buf[192];
        int len = snprintf(buf, sizeof(buf), "PGDIAG-INIT pid=%ld gate=%s env=%s\n",
                           (long)getpid(), pgdiag_enabled ? "on" : "off", v);
        if (len > 0) {
            if (len >= (int)sizeof(buf))
                len = (int)sizeof(buf) - 1;
            ssize_t off = 0;
            while (off < len) {
                ssize_t w = write(2, buf + off, (size_t)(len - off));
                if (w <= 0) break;
                off += w;
            }
        }
    }
}

static void pgdiag_init_once(void)
{
    (void)pthread_once(&pgdiag_once, pgdiag_read_env);
}

static long pgdiag_tid(void)
{
    return (long)syscall(SYS_gettid);
}

static void pgdiag_log(const char *tag, long a, long b)
{
    (void)pthread_once(&pgdiag_once, pgdiag_read_env);
    if (!pgdiag_enabled)
        return;
    char buf[192];
    int len = snprintf(buf, sizeof(buf), "PGDIAG-%s pid=%ld tid=%ld a=%ld b=%ld\n",
                       tag, (long)getpid(), pgdiag_tid(), a, b);
    if (len <= 0)
        return;
    if (len >= (int)sizeof(buf))
        len = (int)sizeof(buf) - 1;
    ssize_t off = 0;
    while (off < len) {
        ssize_t w = write(2, buf + off, (size_t)(len - off));
        if (w <= 0) break;
        off += w;
    }
}
#else
#define pgdiag_init_once() ((void)0)
#define pgdiag_log(tag, a, b) ((void)0)
#endif /* __linux__ */

/* Native engine ABI, pinned by the experimental build script. */
struct Port;
extern void pgl_native_setup(void);
extern void pgl_set_popen_fn(FILE *(*)(const char *, const char *));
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
/* Defined by the pinned postgres-pglite pglitec.c. Only the engine worker accesses these. */
extern volatile bool ignore_till_sync;
extern volatile bool send_ready_for_query;
extern bool pginline_batch_guard;
extern int pginline_copy_mode;
extern bool pginline_copy_entered, pginline_copy_input_started;
extern const uint32_t *pginline_copy_types;
extern int pginline_copy_type_count;
extern void PostgresSendReadyForQueryIfNecessary(void);
extern void pgl_run_atexit_funcs(void);
extern void pgl_native_reset(void);
extern void InvalidateSystemCaches(void);
extern void AtEOXact_LocalBuffers(bool isCommit);
extern void pgl_relcache_reset(void);
extern void pgl_relmap_reset(void);
extern void pgl_typcache_reset(void);
extern void pgl_namespace_reset(void);
extern void pgl_smgr_reset(void);
extern void pgl_ipc_reset(void);
extern void pgl_inval_reset(void);
extern void pgl_ts_cache_reset(void);
extern void pgl_attopt_cache_reset(void);
extern void pgl_spc_cache_reset(void);
extern void pgl_evt_cache_reset(void);
extern void pgl_opr_cache_reset(void);
extern void pgl_ri_cache_reset(void);
extern void pgl_predtest_cache_reset(void);
extern void pgl_acl_cache_reset(void);
extern void pgl_superuser_cache_reset(void);
extern void pgl_plancache_reset(void);
#ifndef _WIN32
/* POSIX PostgreSQL defines this pipe pair in postmaster.c; the Windows
 * build uses PostmasterHandle instead, so the symbol does not exist. */
extern int postmaster_alive_fds[2];
#endif

/* A single experimental engine for the entire process on the default
 * (--single) path. In a gated lifetime (#88 S3+) the worker instead
 * supervises one child postmaster process; see the spawn section. */
static int state;
static const uint8_t *input_bytes;
static size_t input_size, input_offset;
static uint8_t *response;
static size_t response_size, response_capacity;
static int response_failed;
static char *backend_argv[48];

/* Incrementally verify the streamed response's actual message boundaries.
 * No payload is accumulated in native bridge memory for the streaming path. */
static pginline_write_callback stream_writer;
static uint8_t stream_header[5], stream_ready;
static size_t stream_header_size, stream_remaining;
static int stream_invalid;

/* The native worker must never enter managed code: its cwd/fd table and
 * PostgreSQL interrupt state are private. Pass bytes across a fixed native
 * ring to the synchronous interop caller, which invokes the writer. */
#define STREAM_RING_SIZE (256u * 1024u)
static uint8_t stream_ring[STREAM_RING_SIZE];
/* #98 S2 attempt 3: serializes whole streaming/COPY operations (the
 * ring + copy_frame globals are single-operation state). Buffered
 * gated exchanges are unaffected and stay concurrent. */
static pginline_mutex stream_op_lock = PGINLINE_MUTEX_INIT;
static pginline_mutex stream_lock = PGINLINE_MUTEX_INIT;
static pginline_cond stream_changed = PGINLINE_COND_INIT;
static size_t ring_read, ring_count;
static bool ring_done, ring_failed;

/* Demand-driven input: one complete frontend frame at a time. The
 * interop caller reads the source only when COPY FROM requests bytes. */
#define COPY_CHUNK_SIZE (64u * 1024u)
static uint8_t copy_frame[COPY_CHUNK_SIZE + 5];
static size_t copy_frame_size, copy_frame_offset;
static bool copy_need_input, copy_terminal;
static pginline_read_callback copy_reader;

static ssize_t receive_copy(void *buffer, size_t count)
{
    pginline_mutex_lock(&stream_lock);
    if (copy_frame_offset == copy_frame_size) {
        if (copy_terminal || ring_failed) {
            pginline_mutex_unlock(&stream_lock);
            return 0;
        }
        copy_need_input = true;
        pginline_cond_broadcast(&stream_changed);
        while (copy_need_input && !ring_failed)
            pginline_cond_wait(&stream_changed, &stream_lock);
        if (ring_failed) {
            pginline_mutex_unlock(&stream_lock);
            return -1;
        }
    }
    size_t n = copy_frame_size - copy_frame_offset;
    if (n > count) n = count;
    memcpy(buffer, copy_frame + copy_frame_offset, n);
    copy_frame_offset += n;
    pginline_mutex_unlock(&stream_lock);
    return (ssize_t)n;
}

static void reset_ring(void)
{
    pginline_mutex_lock(&stream_lock);
    ring_read = ring_count = 0;
    ring_done = ring_failed = false;
    copy_frame_size = copy_frame_offset = 0;
    copy_need_input = copy_terminal = false;
    pginline_mutex_unlock(&stream_lock);
}

static int publish_stream(const uint8_t *bytes, size_t count)
{
    pginline_mutex_lock(&stream_lock);
    while (count) {
        while (ring_count == STREAM_RING_SIZE && !ring_failed)
            pginline_cond_wait(&stream_changed, &stream_lock);
        if (ring_failed) {
            pginline_mutex_unlock(&stream_lock);
            return -1;
        }
        size_t write_pos = (ring_read + ring_count) % STREAM_RING_SIZE;
        size_t n = STREAM_RING_SIZE - ring_count;
        if (n > STREAM_RING_SIZE - write_pos) n = STREAM_RING_SIZE - write_pos;
        if (n > count) n = count;
        memcpy(stream_ring + write_pos, bytes, n);
        ring_count += n;
        bytes += n; count -= n;
        pginline_cond_broadcast(&stream_changed);
    }
    pginline_mutex_unlock(&stream_lock);
    return 0;
}

static void finish_ring(void)
{
    pginline_mutex_lock(&stream_lock);
    ring_done = true;
    pginline_cond_broadcast(&stream_changed);
    pginline_mutex_unlock(&stream_lock);
}
static int scan_stream(const uint8_t *bytes, size_t length)
{
    while (length) {
        if (stream_ready) return 0; /* no data after terminal Z */
        if (stream_remaining) {
            size_t n = length < stream_remaining ? length : stream_remaining;
            if (stream_header[0] == 'Z') {
                if (n != 1 || (*bytes != 'I' && *bytes != 'T' && *bytes != 'E'))
                    return 0;
                stream_ready = *bytes;
            }
            bytes += n; length -= n; stream_remaining -= n;
            if (!stream_remaining) stream_header_size = 0;
            continue;
        }
        size_t n = 5 - stream_header_size;
        if (n > length) n = length;
        memcpy(stream_header + stream_header_size, bytes, n);
        stream_header_size += n; bytes += n; length -= n;
        if (stream_header_size == 5) {
            uint32_t size = ((uint32_t)stream_header[1] << 24) |
                ((uint32_t)stream_header[2] << 16) |
                ((uint32_t)stream_header[3] << 8) | stream_header[4];
            if (size < 4 || size > 0x7fffffffu ||
                (stream_header[0] == 'Z' && size != 5))
                return 0;
            stream_remaining = size - 4;
            if (!stream_remaining) stream_header_size = 0;
        }
    }
    return 1;
}

static ssize_t receive_bytes(void *buffer, size_t count)
{
    size_t available = input_size - input_offset;
    if (!available && copy_reader && pginline_copy_input_started)
        return receive_copy(buffer, count);
    if (count > available)
        count = available;
    if (count)
        memcpy(buffer, input_bytes + input_offset, count);
    input_offset += count;
    return (ssize_t) count;
}

static ssize_t send_bytes(void *buffer, size_t count)
{
    if (stream_writer) {
        if (stream_invalid || !scan_stream(buffer, count) ||
            publish_stream(buffer, count)) {
            stream_invalid = 1;
            return -1;
        }
        return (ssize_t) count;
    }
    /* Bound memory use for buffered exchanges. */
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
    stream_header_size = stream_remaining = 0;
    stream_ready = 0; stream_invalid = 0;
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

/* Every synchronous exchange has exactly one terminal ReadyForQuery.
 * Reject a premature/duplicate boundary before exposing the response. */
static int response_ready_at_end(void)
{
    size_t pos = 0;
    while (response_size - pos >= 5) {
        const uint8_t *p = response + pos + 1;
        uint32_t n = ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16)
                   | ((uint32_t)p[2] << 8) | p[3];
        if (n < 4 || n > response_size - pos - 1)
            return 0;
        if (response[pos] == 'Z')
            return n == 5 && response_size - pos == 6 &&
                   (p[4] == 'I' || p[4] == 'T' || p[4] == 'E');
        pos += 1 + n;
    }
    return 0;
}

static int pump(int closing)
{
    while (input_offset < input_size || pq_buffer_remaining_data() > 0) {
        int rc = pgl_native_pump();
        /* CopyData is supplied only inside COPY, not while recovering or
         * reading subsequent top-level protocol messages. */
        pginline_copy_input_started = false;
        if (rc == 100) {
            PostgresMainLongJmp();
            /* pgl_longjmp sets send_ready_for_query before recovery sets
             * ignore_till_sync. Match the regular PostgreSQL main loop:
             * recompute readiness AFTER recovery; an extended-protocol ERROR
             * must discard messages up to Sync, without an early ReadyForQuery. */
            send_ready_for_query = !ignore_till_sync;
        } else if (rc != -1) {
            /* postgres-pglite returns PGLITE_EXIT_ALIVE (99) on
             * Terminate while embedding is active; the native trampoline
             * catches that exit without terminating the host process. */
            if (closing && rc == 99 && input_offset == input_size && !response_failed)
                return 0;
            return PGINLINE_ENGINE_FAILED;
        }
        if (stream_invalid)
            return PGINLINE_ENGINE_FAILED;
        if (response_failed)
            return PGINLINE_RESPONSE_LIMIT;
    }
    return 0;
}


static int32_t buffer_copy(pginline_buffer *out, const void *data, size_t length)
{
    *out = (pginline_buffer){0};
    if (!length) return PGINLINE_OK;
    uint8_t *copy = malloc(length);
    if (!copy) return PGINLINE_OUT_OF_MEMORY;
    memcpy(copy, data, length);
    out->data = copy; out->length = length;
    return PGINLINE_OK;
}

static int32_t fail(pginline_buffer *out, int32_t status, const char *message)
{
    (void)buffer_copy(out, message, strlen(message));
    return status;
}
/* Preserve the first startup/shutdown diagnostic if cleanup also fails.
 * An error in the scope must not silently disappear behind a PG error.
 * Never reenter a poisoned backend to attempt a normal SQL shutdown. */
static int32_t cleanup_fail(pginline_buffer *out,int32_t status)
{
    static const char suffix[] = "PostgreSQL worker resource cleanup failed";
    if (status == PGINLINE_OK)
        return fail(out, PGINLINE_ISOLATION_FAILED, suffix);
    if (!out || !out->data || !out->length)
        return fail(out, PGINLINE_ISOLATION_FAILED, suffix);
    if (out->length > SIZE_MAX - sizeof(suffix) - 2)
        return PGINLINE_ISOLATION_FAILED;
    size_t old = out->length, length = old+2+sizeof(suffix)-1;
    uint8_t *joined = realloc(out->data,length);
    if (joined) {
        memcpy(joined+old,"; ",2);
        memcpy(joined+old+2,suffix,sizeof(suffix)-1);
        out->data = joined;
        out->length = length;
    }
    return PGINLINE_ISOLATION_FAILED;
}
static int32_t engine_fail(pginline_buffer *out, int32_t status, const char *fallback)
{
    const char *message = pginline_diagnostic();
    return fail(out, status, message ? message : fallback);
}
static FILE *deny_program(const char *command, const char *mode)
{
    (void)command; (void)mode; errno = EPERM; return NULL;
}

/* Distinct callback return values: upstream pgl_native_call returns a
 * nonnegative exit status when it catches exit(). Never confuse exit(0)
 * with successful return. All PG calls including recovery are contained
 * by an outer trampoline. abort/_exit/native faults remain fatal. */
#define CALL_OK 0x5047
#define CALL_FAILED (-1)
#define CALL_LIMIT (-2)

static int startup_call(int argc, char **argv)
{
    if (pgl_native_call(pgl_backend_main, argc, argv) != 99) return CALL_FAILED;
    pgl_startPGlite();
    static const char parameters[] =
        "user\0postgres\0database\0postgres\0client_encoding\0UTF8\0";
    uint8_t startup[8 + sizeof(parameters)];
    put_u32(startup, (uint32_t)sizeof(startup));
    put_u32(startup + 4, 196608u);
    memcpy(startup + 8, parameters, sizeof(parameters));
    begin_exchange(startup, sizeof(startup));
    int rc = ProcessStartupPacket(pgl_getMyProcPort(), true, true);
    if (!rc) { pgl_sendConnData(); pgl_pq_flush(); }
    end_exchange();
    return rc || response_failed || contains_message('E') ||
        !contains_message('R') || !contains_message('Z') ? CALL_FAILED : CALL_OK;
}

static int query_call(int argc, char **argv)
{
    (void)argc; (void)argv;
    int rc = pump(0);
    if (!rc) { PostgresSendReadyForQueryIfNecessary(); pgl_pq_flush(); }
    if (rc == PGINLINE_RESPONSE_LIMIT || response_failed) return CALL_LIMIT;
    return rc ? CALL_FAILED : CALL_OK;
}

static int close_call(int argc, char **argv)
{
    (void)argc; (void)argv;
    static const uint8_t terminate[] = {'X', 0, 0, 0, 4};
    begin_exchange(terminate, sizeof(terminate));
    int rc = pump(1);
    end_exchange();
    if (rc) return CALL_FAILED;
    /* Flush backend-local catalog caches (syscache, relcache/smgr and
     * registered callbacks) while descriptors and contexts are still
     * valid. A later lifetime re-creates these caches from its own
     * cluster; stale entries would reference closed files. */
    InvalidateSystemCaches();
    pgl_setPGliteActive(0);
    pgl_run_atexit_funcs();
    /* The exit callbacks just ran (including ProcKill via the atexit
     * shim); let the next lifetime register them again. */
    pgl_ipc_reset();
    /* Per-lifetime startup registers invalidation callbacks again; clear
     * the previous lifetime's registrations before dropping their caches. */
    pgl_inval_reset();
    /* Forget the remaining backend-local caches last: invalidation and
     * exit callbacks can reopen catalog relations, so every lazy-init
     * cache must be dropped after them and before the fd reset below.
     * Each cache is recreated by the next lifetime's startup. */
    AtEOXact_LocalBuffers(false);
    pgl_relcache_reset();
    pgl_relmap_reset();
    pgl_typcache_reset();
    pgl_namespace_reset();
    pgl_smgr_reset();
    pgl_ts_cache_reset();
    pgl_attopt_cache_reset();
    pgl_spc_cache_reset();
    pgl_evt_cache_reset();
    pgl_opr_cache_reset();
    pgl_ri_cache_reset();
    pgl_predtest_cache_reset();
    pgl_acl_cache_reset();
    pgl_superuser_cache_reset();
    pgl_plancache_reset();
    pgl_native_reset();
#ifndef _WIN32
    /* Forget the postmaster-alive pipe descriptors: they belonged to
     * this worker's fd table, and the next lifetime must recreate the
     * pipe instead of inheriting stale numbers that its own self-pipe
     * can collide with. */
    postmaster_alive_fds[0] = postmaster_alive_fds[1] = -1;
#endif
    /* Restore the remaining per-backend sync flags to their initial
     * values so a later lifetime in this process starts clean. */
    ignore_till_sync = false;
    send_ready_for_query = false;
    return CALL_OK;
}

/* ---- S3 internal spawn-child prototype + S4 socket transport
 * foundation (issue #88, Linux only) ----
 * Reachable only through the internal gate PGINLINE_SPAWN_CHILD_PROTOTYPE=1
 * in the host process environment. There is deliberately still no
 * public ABI in S4: a gated lifetime spawns the bundled bin/postgres
 * from the resolved runtime directory as a supervised child
 * postmaster on a private unix socket, completes a full startup
 * handshake per pooled connection, and exchanges forward the managed
 * wire bytes over the handle's own connection (simple + extended
 * unnamed only; streaming/COPY reject explicitly until S5). A gated
 * lifetime can never fall back to the default --single backend.
 *
 * Orphan safety (Linux): the child sets PR_SET_PDEATHSIG=SIGINT before
 * exec, so a dying host/worker thread makes the kernel ask the
 * postmaster for a fast shutdown (SIGINT; a smart SIGTERM shutdown
 * would wait for connected backends and could leave the orphan alive).
 * The classic fork/prctl race is closed by comparing getppid() with the
 * pid captured before fork. Platforms without PR_SET_PDEATHSIG have no
 * parent-death mechanism usable inside an exec'd postmaster, so the
 * prototype is explicitly gated off there (spawn_child_start fails and
 * stays fail-closed) instead of spawning unsupervised. */
static volatile int spawn_lifetime;

static void spawn_set_error(char *err, size_t err_size, const char *message)
{
    if (err && err_size)
        snprintf(err, err_size, "%s", message);
}

#if defined(__linux__) && !defined(_WIN32)
/* S4-C5 link-risk mitigation (F-S3-1): the engine link wraps getenv/setenv/kill
 * for the embedded archive objects (host_isolation.c) via --wrap, which
 * makes __real_getenv/__real_setenv/__real_kill resolvable only in that link. A hard
 * __real_* reference here would fail to link (with -z,defs) in any other
 * context. The declarations are therefore WEAK: in the wrapped engine
 * link __real_* resolves to the real libc calls and is used; in an
 * unwrapped link the weak symbols are null and the helpers fall back to
 * the plain libc getenv/setenv/kill, which are the real calls there. The plain
 * references in the fallback branches are dead in the wrapped link (the
 * weak symbol is non-null) and are rewired by --wrap to __wrap_* only in
 * that same link, so no path reads the private worker environment via
 * the wrapped symbol. Inventory is pinned in step4-route-decision-update.md;
 * final link proof remains the CI native build. spawn_host_setenv exists
 * because spawn_child_start must publish LD_LIBRARY_PATH/PGINLINE_DATA_DIR
 * in the REAL environment for the fork+exec gated child: a plain setenv
 * here would be rewired to the private worker list and the child would
 * inherit neither (pr-102 corrective, CI run 51394239552). */
extern char *__real_getenv(const char *name) __attribute__((weak));
extern int __real_setenv(const char *name, const char *value, int overwrite) __attribute__((weak));
extern int __real_kill(pid_t pid, int signo) __attribute__((weak));

static const char *spawn_host_getenv(const char *name)
{
    return __real_getenv ? __real_getenv(name) : getenv(name);
}

static int spawn_host_setenv(const char *name, const char *value)
{
    return __real_setenv ? __real_setenv(name, value, 1) : setenv(name, value, 1);
}

static int spawn_host_kill(pid_t pid, int signo)
{
    return __real_kill ? __real_kill(pid, signo) : kill(pid, signo);
}

static pid_t spawn_pid = -1;
/* Guards spawn_pid reaping (#98 S2): gated exchanges run on calling
 * threads concurrently with the worker, so the child-exit check must
 * not race two waitpid reaps of the same pid. Serialized stop/start
 * paths run under the managed close drain, so they stay outside this
 * lock; lock order is spawn_pid_lock -> spawn_pool_lock only. */
static pginline_mutex spawn_pid_lock = PGINLINE_MUTEX_INIT;
static char spawn_sock_dir[1024];
static char spawn_sock_path[108];
static char spawn_log_path[1100];

static long long spawn_now_ms(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (long long)ts.tv_sec * 1000LL + ts.tv_nsec / 1000000LL;
}

static void spawn_sleep_ms(long ms)
{
    struct timespec req = { ms / 1000, (ms % 1000) * 1000000L };
    while (nanosleep(&req, &req) != 0 && errno == EINTR) { }
}

static void spawn_cleanup_sockdir(void)
{
    if (spawn_sock_path[0]) unlink(spawn_sock_path);
    if (spawn_log_path[0]) unlink(spawn_log_path);
    if (spawn_sock_dir[0]) rmdir(spawn_sock_dir);
    spawn_sock_path[0] = spawn_log_path[0] = spawn_sock_dir[0] = '\0';
}

/* Reap-check the supervised child (#88 S6-C2/C3; #98 S2: callable from
 * gated exchange threads as well as the worker, serialized by
 * spawn_pid_lock so concurrent checks cannot double-reap).
 * Returns 1 when the child has exited: it is reaped here and spawn_pid
 * cleared, so a later stop only removes the socket directory. Returns
 * 0 while it runs (a waitpid error leaves the I/O path to decide). */
static int spawn_child_exited(void)
{
    int exited = 0;
    pginline_mutex_lock(&spawn_pid_lock);
    if (spawn_pid > 0) {
        int status = 0;
        pid_t rc = waitpid(spawn_pid, &status, WNOHANG);
        if (rc == spawn_pid) { spawn_pid = -1; exited = 1; }
    }
    pginline_mutex_unlock(&spawn_pid_lock);
    return exited;
}

/* Returns 1 when reaped (status stored), 0 on timeout, -1 on error. */
static int spawn_wait_ms(pid_t pid, int timeout_ms, int *status)
{
    long long deadline = spawn_now_ms() + timeout_ms;
    for (;;) {
        int st;
        pid_t rc = waitpid(pid, &st, WNOHANG);
        if (rc == pid) { *status = st; return 1; }
        if (rc < 0 && errno != EINTR) return -1;
        if (spawn_now_ms() >= deadline) return 0;
        spawn_sleep_ms(25);
    }
}

/* ---- S4 socket transport foundation ----
 * Protocol choice (step4-route-decision-update.md, S4-C1): direct PG
 * frontend/backend wire protocol over the private unix socket. The
 * bridge forwards the managed wire bytes verbatim to the session's
 * connection and reads the response through ReadyForQuery -- the same
 * transparency the pinned upstream multiple_process pool implements
 * (pool.rs Conn::Roundtrip write wire / read_response until 'Z').
 * libpq-in-bridge is rejected on facts (no libpq headers/library in the
 * pinned staged payload or bridge link), a Rust pool port is rejected
 * (no Rust runtime is linked; its self-heal reconnect would silently
 * switch backend and lose transaction state mid-session).
 *
 * Pool bound (S4-C3): the child is spawned with max_connections=8 (S3).
 * PostgreSQL's default superuser_reserved_connections=3 (pinned
 * guc_tables.c) stays reserved, so at most 5 simultaneous session
 * connections may exist, the default session's connection included.
 * Cancel connections are short-lived postmaster-handled sockets (no
 * backend slot) and the readiness connection is reused as the default
 * session's connection, so neither consumes a pool slot. */
#define SPAWN_POOL_USABLE 5
/* PG_PROTOCOL(1234,5678) from pinned pqcomm.h: the CancelRequest code. */
#define SPAWN_CANCEL_REQUEST_CODE 80877102u
#define SPAWN_RESPONSE_LIMIT (16u * 1024u * 1024u)

struct spawn_connection {
    int used;
    pginline_session_handle handle;
    int fd;
    int32_t backend_pid;
    int32_t backend_secret;
    int poisoned;
    /* #98 S2 attempt 2: per-connection IO thread, created BY the
     * native worker thread after its unshare(CLONE_FILES) isolation
     * (host_isolation.c), so it shares the worker's private fd table
     * where the handshake socket fd is valid. The IO thread is the
     * only thread that ever sends/receives on fd; any calling thread
     * submits one exchange at a time through the io_* fields under
     * the slot lock and waits on the slot condvar. All io_* fields
     * are guarded by spawn_slot_locks[slot]. */
    pginline_thread io_thread;
    int io_started;
    int io_stopping;
    int io_inflight;
    int io_job_ready;
    int io_job_done;
    int io_busy;
    int32_t io_result;
    int io_fd;
    const uint8_t *io_input;
    size_t io_length;
    pginline_buffer *io_out;
    pginline_session_handle io_handle;
    /* #98 S2 attempt 3: streaming/COPY jobs ride the same slot queue;
     * the IO thread pumps response frames into the shared stream ring
     * (drained by the submitter's writer callback) and, for COPY FROM,
     * pulls demand frames via the existing copy_need_input protocol. */
    int io_streaming;
    int io_copy_mode;
    int io_expect_binary;
    int io_expected_columns;
    uint8_t io_ready;
};
static struct spawn_connection spawn_pool[SPAWN_POOL_USABLE];
static pginline_mutex spawn_pool_lock = PGINLINE_MUTEX_INIT;
/* One lock+condvar per pooled slot serializes submission/framing on
 * that connection (protocol framing is per-connection) while
 * independent connections' IO threads proceed concurrently. Lock
 * order is always slot lock -> spawn_pool_lock; the cancel hook takes
 * spawn_pool_lock alone (its own short-lived socket, created and used
 * on the calling thread) and never touches a slot lock. */
static pginline_mutex spawn_slot_locks[SPAWN_POOL_USABLE] = {
    PGINLINE_MUTEX_INIT, PGINLINE_MUTEX_INIT, PGINLINE_MUTEX_INIT,
    PGINLINE_MUTEX_INIT, PGINLINE_MUTEX_INIT };
static pginline_cond spawn_slot_changed[SPAWN_POOL_USABLE] = {
    PGINLINE_COND_INIT, PGINLINE_COND_INIT, PGINLINE_COND_INIT,
    PGINLINE_COND_INIT, PGINLINE_COND_INIT };
static int spawn_slot_indexes[SPAWN_POOL_USABLE] = { 0, 1, 2, 3, 4 };
static void *gated_io_thread_main(void *argument);

static uint32_t spawn_read_be32(const uint8_t *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8) | p[3];
}

static int spawn_send_exact(int fd, const uint8_t *bytes, size_t length)
{
    while (length) {
        ssize_t sent = send(fd, bytes, length, MSG_NOSIGNAL);
        if (sent < 0 && errno == EINTR) continue;
        if (sent <= 0) return -1;
        bytes += sent;
        length -= (size_t)sent;
    }
    return 0;
}

static int spawn_recv_exact(int fd, uint8_t *bytes, size_t length)
{
    while (length) {
        ssize_t got = recv(fd, bytes, length, 0);
        if (got < 0 && errno == EINTR) continue;
        if (got <= 0) return -1;
        bytes += got;
        length -= (size_t)got;
    }
    return 0;
}

/* Publish one pooled connection and start its IO thread. CALLER
 * CONTEXT: the native worker thread only (spawn_child_start readiness
 * and spawn_pool_add both run there) -- creating the thread here, after
 * the worker's unshare(CLONE_FILES) isolation, is what makes the
 * handshake fd valid on the IO thread. Returns 0 on success; on
 * thread-creation failure the slot is cleared and the fd closed
 * (still in the worker's table) and -1 is returned. */
static int spawn_pool_store(int slot, pginline_session_handle handle, int fd,
                            int32_t backend_pid, int32_t backend_secret)
{
    pginline_mutex_lock(&spawn_pool_lock);
    spawn_pool[slot].used = 1;
    spawn_pool[slot].handle = handle;
    spawn_pool[slot].fd = fd;
    spawn_pool[slot].backend_pid = backend_pid;
    spawn_pool[slot].backend_secret = backend_secret;
    spawn_pool[slot].poisoned = 0;
    pginline_mutex_unlock(&spawn_pool_lock);
    pginline_thread thread;
    int rc = pginline_thread_create(&thread, gated_io_thread_main,
                                    &spawn_slot_indexes[slot]);
    if (rc) {
        pginline_mutex_lock(&spawn_pool_lock);
        if (spawn_pool[slot].fd >= 0)
            close(spawn_pool[slot].fd);
        memset(&spawn_pool[slot], 0, sizeof(spawn_pool[slot]));
        spawn_pool[slot].fd = -1;
        pginline_mutex_unlock(&spawn_pool_lock);
        return -1;
    }
    pginline_mutex_lock(&spawn_slot_locks[slot]);
    spawn_pool[slot].io_thread = thread;
    spawn_pool[slot].io_started = 1;
    pginline_mutex_unlock(&spawn_slot_locks[slot]);
    return 0;
}

/* Stop one slot's IO thread: wait out any in-flight exchange (the
 * submitter clears io_inflight only after consuming the result),
 * flag stopping, then join WITHOUT holding the slot lock (the IO
 * thread needs it to publish completion/exit). Caller must not hold
 * the slot lock. Idempotent; a resilience no-op when never started. */
static void gated_slot_stop_io(int slot)
{
    pginline_thread thread;
    int started;
    pginline_mutex_lock(&spawn_slot_locks[slot]);
    while (spawn_pool[slot].io_inflight)
        pginline_cond_wait(&spawn_slot_changed[slot], &spawn_slot_locks[slot]);
    spawn_pool[slot].io_stopping = 1;
    started = spawn_pool[slot].io_started;
    thread = spawn_pool[slot].io_thread;
    spawn_pool[slot].io_started = 0;
    pginline_cond_broadcast(&spawn_slot_changed[slot]);
    pginline_mutex_unlock(&spawn_slot_locks[slot]);
    if (started) {
        pgdiag_log("SLOT-JOIN-BEGIN", slot, 0);
        pginline_thread_join(thread);
        pgdiag_log("SLOT-JOIN-DONE", slot, 0);
    }
}

/* Close every pooled connection and clear the map. Each slot's IO
 * thread is stopped and joined first (worker context), so no thread
 * can be mid-framing when its fd closes; the cancel hook only copies
 * fields under spawn_pool_lock, so clearing a slot makes a racing
 * cancel find no slot and publish nothing. Idempotent. */
static void spawn_pool_close_all(void)
{
    pgdiag_log("POOL-CLOSE-BEGIN", 0, 0);
    for (int i = 0; i < SPAWN_POOL_USABLE; ++i) {
        gated_slot_stop_io(i);
        pginline_mutex_lock(&spawn_slot_locks[i]);
        pginline_mutex_lock(&spawn_pool_lock);
        if (spawn_pool[i].used && spawn_pool[i].fd >= 0)
            close(spawn_pool[i].fd);
        memset(&spawn_pool[i], 0, sizeof(spawn_pool[i]));
        spawn_pool[i].fd = -1;
        pginline_mutex_unlock(&spawn_pool_lock);
        pginline_mutex_unlock(&spawn_slot_locks[i]);
    }
    pgdiag_log("POOL-CLOSE-END", 0, 0);
}

static size_t spawn_append_bytes(uint8_t *out, size_t off, const char *text)
{
    size_t n = strlen(text);
    memcpy(out + off, text, n);
    return off + n;
}

/* One startup-handshake attempt on a fresh connection: protocol 3.0
 * startup packet (user/database/client_encoding, as pinned upstream
 * Engine::build_startup_packet), then AuthenticationOk +
 * ParameterStatus + BackendKeyData + ReadyForQuery are all required
 * before success. The template seed is initdb --auth=trust (pinned
 * stage script + template pg_hba.conf), so AuthenticationOk is the
 * only method this foundation accepts; any other auth request (and
 * any protocol violation) is a permanent failure -- explicit, never a
 * fallback. Connect/readiness=EAGAIN/EOF style failures and
 * not-ready ErrorResponses (SQLSTATE 57P03/57P02/53300, #98 S2) are
 * transient (-1); the caller retries to its deadline.
 * Returns 0 with fd/pid/secret stored, -1 transient, -2 permanent. */
static int spawn_handshake_once(const char *path, int *fd_out,
                                int32_t *backend_pid, int32_t *backend_secret,
                                char *err, size_t err_size)
{
    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return -1;
    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    size_t path_len = strlen(path);
    if (path_len >= sizeof(addr.sun_path)) {
        close(fd);
        spawn_set_error(err, err_size,
            "Spawn-child socket path does not fit sun_path");
        return -2;
    }
    memcpy(addr.sun_path, path, path_len + 1);
    if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        close(fd);
        return -1;
    }
    struct timeval timeout = { 2, 0 };
    (void)setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
    (void)setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout));
    uint8_t packet[512];
    size_t off = 8;
    off = spawn_append_bytes(packet, off, "user"); packet[off++] = 0;
    off = spawn_append_bytes(packet, off, "postgres"); packet[off++] = 0;
    off = spawn_append_bytes(packet, off, "database"); packet[off++] = 0;
    off = spawn_append_bytes(packet, off, "postgres"); packet[off++] = 0;
    off = spawn_append_bytes(packet, off, "client_encoding"); packet[off++] = 0;
    off = spawn_append_bytes(packet, off, "UTF8"); packet[off++] = 0;
    packet[off++] = 0;
    put_u32(packet, (uint32_t)off);
    put_u32(packet + 4, 196608u); /* protocol 3.0 */
    if (spawn_send_exact(fd, packet, off) != 0) {
        close(fd);
        return -1;
    }
    int auth_ok = 0, have_key = 0, parameters = 0;
    int32_t pid = 0, secret = 0;
    for (;;) {
        uint8_t header[5];
        if (spawn_recv_exact(fd, header, sizeof(header)) != 0) {
            close(fd);
            return -1;
        }
        uint32_t length = spawn_read_be32(header + 1);
        if (length < 4 || length > 1024u * 1024u) {
            char message[256];
            snprintf(message, sizeof(message),
                "Spawn-child startup handshake: invalid message length %u from postmaster",
                length);
            spawn_set_error(err, err_size, message);
            close(fd);
            return -2;
        }
        size_t body_size = length - 4;
        uint8_t *body = NULL;
        if (body_size) {
            body = malloc(body_size);
            if (!body) {
                spawn_set_error(err, err_size,
                    "Spawn-child startup handshake: out of memory");
                close(fd);
                return -2;
            }
            if (spawn_recv_exact(fd, body, body_size) != 0) {
                free(body);
                close(fd);
                return -1;
            }
        }
        switch (header[0]) {
            case 'R': {
                uint32_t method = body_size >= 4 ? spawn_read_be32(body) : UINT32_MAX;
                if (method != 0) {
                    char message[384];
                    snprintf(message, sizeof(message),
                        "Spawn-child startup handshake: unsupported authentication method %u; the template seed is trust (AuthenticationOk expected), refusing explicit auth fallback",
                        method);
                    spawn_set_error(err, err_size, message);
                    free(body);
                    close(fd);
                    return -2;
                }
                auth_ok = 1;
                break;
            }
            case 'S':
                parameters++;
                break;
            case 'K':
                if (body_size != 8) {
                    spawn_set_error(err, err_size,
                        "Spawn-child startup handshake: malformed BackendKeyData length");
                    free(body);
                    close(fd);
                    return -2;
                }
                pid = (int32_t)spawn_read_be32(body);
                secret = (int32_t)spawn_read_be32(body + 4);
                have_key = 1;
                break;
            case 'Z':
                free(body);
                if (!auth_ok || !have_key || parameters < 1) {
                    char message[384];
                    snprintf(message, sizeof(message),
                        "Spawn-child startup handshake: ReadyForQuery before handshake completion (auth_ok=%d backend_key=%d parameter_status=%d)",
                        auth_ok, have_key, parameters);
                    spawn_set_error(err, err_size, message);
                    close(fd);
                    return -2;
                }
                /* Session blocking semantics from here on: the
                 * handshake timeouts must not cut a long exchange. */
                struct timeval no_timeout = { 0, 0 };
                (void)setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO,
                                 &no_timeout, sizeof(no_timeout));
                (void)setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO,
                                 &no_timeout, sizeof(no_timeout));
                *fd_out = fd;
                *backend_pid = pid;
                *backend_secret = secret;
                return 0;
            case 'E': {
                char message[512];
                char detail[256];
                char code[16];
                snprintf(detail, sizeof(detail), "%s",
                         "postmaster rejected startup");
                code[0] = '\0';
                for (size_t i = 0; i + 1 < body_size; ++i) {
                    if (body[i] == 'M' || body[i] == 'C') {
                        char *target = body[i] == 'M' ? detail : code;
                        size_t limit = body[i] == 'M' ? sizeof(detail)
                                                      : sizeof(code);
                        size_t n = 0;
                        while (i + 1 + n < body_size && body[i + 1 + n] &&
                               n + 1 < limit) {
                            target[n] = (char)body[i + 1 + n];
                            n++;
                        }
                        target[n] = '\0';
                    }
                }
                snprintf(message, sizeof(message),
                    "Spawn-child startup handshake: %s", detail);
                spawn_set_error(err, err_size, message);
                free(body);
                close(fd);
                /* #98 S2 root cause: a postmaster that is still
                 * starting up (or in recovery) answers a startup
                 * packet with a FATAL ErrorResponse -- SQLSTATE
                 * 57P03 cannot_connect_now -- which this code used
                 * to classify as permanent (-2), aborting the whole
                 * lifetime on the first attempt (native status 4).
                 * Not-ready rejections are transient: the caller
                 * retries on a fresh connection until its deadline
                 * (genuine startup death is caught by the caller's
                 * child-exit check; other SQLSTATEs stay permanent
                 * and fail closed immediately). */
                if (!strcmp(code, "57P03") || !strcmp(code, "57P02") ||
                    !strcmp(code, "53300") ||
                    strstr(detail, "starting up") != NULL ||
                    strstr(detail, "recovery mode") != NULL)
                    return -1;
                return -2;
            }
            case 'N':
                break;
            default: {
                char message[256];
                snprintf(message, sizeof(message),
                    "Spawn-child startup handshake: unexpected message type 0x%02x before ReadyForQuery",
                    header[0]);
                spawn_set_error(err, err_size, message);
                free(body);
                close(fd);
                return -2;
            }
        }
        free(body);
    }
}

/* Allocate and handshake one pooled connection for `handle`.
 * Worker context; allocation is serialized by api_lock. The slot is
 * marked used only after a completed handshake, so a failed allocation
 * never strands a half-open entry. Unknown/duplicate/exhaustion are
 * explicit rejects before any connection is stored. */
static int32_t spawn_pool_add(pginline_session_handle handle,
                              char *err, size_t err_size)
{
    int slot = -1;
    pginline_mutex_lock(&spawn_pool_lock);
    for (int i = 0; i < SPAWN_POOL_USABLE; ++i) {
        if (spawn_pool[i].used && spawn_pool[i].handle == handle) {
            pginline_mutex_unlock(&spawn_pool_lock);
            spawn_set_error(err, err_size,
                "Spawn-child session handle is already allocated");
            return PGINLINE_INVALID_ARGUMENT;
        }
        if (!spawn_pool[i].used && slot < 0) slot = i;
    }
    pginline_mutex_unlock(&spawn_pool_lock);
    if (slot < 0) {
        spawn_set_error(err, err_size,
            "Spawn-child session pool exhausted: usable bound is 5 connections (max_connections=8 minus 3 reserved superuser connections), default session included");
        return PGINLINE_INVALID_STATE;
    }
    /* #98 S2: generous but bounded readiness deadline (CI load);
     * not-ready handshakes retry until it expires, then fail closed. */
    long long deadline = spawn_now_ms() + 60000;
    for (;;) {
        if (spawn_child_exited()) {
            spawn_set_error(err, err_size,
                "Spawn-child postmaster exited before session allocation completed; refusing to fall back to the default backend");
            return PGINLINE_ENGINE_FAILED;
        }
        int fd = -1;
        int32_t pid = 0, secret = 0;
        char message[512];
        message[0] = '\0';
        int rc = spawn_handshake_once(spawn_sock_path, &fd, &pid, &secret,
                                      message, sizeof(message));
        if (rc == 0) {
            if (spawn_pool_store(slot, handle, fd, pid, secret) != 0) {
                spawn_set_error(err, err_size,
                    "Cannot start the spawn-child session IO thread; refusing to fall back to the default backend");
                return PGINLINE_OUT_OF_MEMORY;
            }
            return PGINLINE_OK;
        }
        if (rc == -2) {
            spawn_set_error(err, err_size,
                message[0] ? message :
                "Spawn-child startup handshake failed permanently");
            return PGINLINE_STARTUP_FAILED;
        }
        if (spawn_now_ms() >= deadline) {
            spawn_set_error(err, err_size,
                "Spawn-child startup handshake never completed within 60s; refusing to fall back to the default backend");
            return PGINLINE_STARTUP_FAILED;
        }
        spawn_sleep_ms(50);
    }
}

/* Per-connection cancel (S4-C4): copy the target backend pid+secret
 * captured at handshake under spawn_pool_lock, then send a
 * CancelRequestPacket (pinned pqcomm.h: total length 16, code
 * PG_PROTOCOL(1234,5678)=80877102, backendPID, cancelAuthCode) on a
 * fresh short-lived socket connection to the postmaster. The session
 * connection itself is never touched, so other sessions and this
 * session's own stream stay intact. Called from pginline_cancel
 * (cancel.c) on the interop thread; publication of the pool is
 * guarded by spawn_pool_lock. Returns 0 when the packet was sent. */
int pginline_spawn_cancel(pginline_session_handle handle)
{
    int32_t backend_pid = 0, backend_secret = 0;
    char path[108];
    int found = 0;
    path[0] = '\0';
    pginline_mutex_lock(&spawn_pool_lock);
    for (int i = 0; i < SPAWN_POOL_USABLE; ++i) {
        if (spawn_pool[i].used && !spawn_pool[i].poisoned &&
            spawn_pool[i].handle == handle) {
            backend_pid = spawn_pool[i].backend_pid;
            backend_secret = spawn_pool[i].backend_secret;
            found = 1;
            break;
        }
    }
    if (found)
        snprintf(path, sizeof(path), "%s", spawn_sock_path);
    pginline_mutex_unlock(&spawn_pool_lock);
    if (!found || !path[0]) return -1;
    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return -1;
    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    if (strlen(path) >= sizeof(addr.sun_path)) { close(fd); return -1; }
    memcpy(addr.sun_path, path, strlen(path) + 1);
    struct timeval timeout = { 2, 0 };
    (void)setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
    (void)setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout));
    if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        close(fd);
        return -1;
    }
    uint8_t packet[16];
    put_u32(packet, (uint32_t)sizeof(packet));
    put_u32(packet + 4, SPAWN_CANCEL_REQUEST_CODE);
    put_u32(packet + 8, (uint32_t)backend_pid);
    put_u32(packet + 12, (uint32_t)backend_secret);
    int sent = spawn_send_exact(fd, packet, sizeof(packet));
    close(fd);
    return sent == 0 ? 0 : -1;
}
#endif /* __linux__ */

static int spawn_prototype_enabled(void)
{
#if defined(__linux__) && !defined(_WIN32)
    const char *value = spawn_host_getenv("PGINLINE_SPAWN_CHILD_PROTOTYPE");
    return value && !strcmp(value, "1");
#elif defined(_WIN32)
    /* Read the REAL Win32 process environment, not the CRT environ copy:
     * the managed host sets variables via SetEnvironmentVariableW, which
     * updates the process env block but not this DLL's CRT snapshot (the
     * mingw CRT environ is initialized at load). A CRT getenv here missed
     * in-process gate changes and opened embedded instead of refusing
     * (pr-102 corrective n=3/3, windows-port run 51519087337). */
    char value[8];
    DWORD got = GetEnvironmentVariableA("PGINLINE_SPAWN_CHILD_PROTOTYPE",
                                        value, (DWORD)sizeof(value));
    return got == 1 && value[0] == '1';
#else
    const char *value = getenv("PGINLINE_SPAWN_CHILD_PROTOTYPE");
    return value && !strcmp(value, "1");
#endif
}

static int spawn_child_stop(char *err, size_t err_size);

#if defined(__linux__) && !defined(_WIN32)
static int spawn_child_start(const char *data_dir, const char *runtime_dir,
                             char *err, size_t err_size)
{
    char message[512];
    if (spawn_pid > 0) {
        spawn_set_error(err, err_size,
            "Spawn-child prototype already has a supervised child");
        return -1;
    }
    /* sun_path is 108 bytes; reserve room for the mkdtemp suffix and
     * "/.s.PGSQL.5432" before creating anything. */
    if (strlen(data_dir) + 30 >= 108) {
        spawn_set_error(err, err_size,
            "Spawn-child prototype: data directory path leaves no room for a private unix socket path (<108 bytes)");
        return -1;
    }
    size_t program_len = strlen(runtime_dir) + strlen("/bin/postgres") + 1;
    char *program = malloc(program_len);
    if (!program) {
        spawn_set_error(err, err_size, "Cannot allocate spawn-child program path");
        return -1;
    }
    snprintf(program, program_len, "%s/bin/postgres", runtime_dir);
    if (access(program, X_OK) != 0) {
        int saved = errno;
        snprintf(message, sizeof(message),
            "Spawn-child prototype: staged runtime has no executable bin/postgres at '%s' (%s); refusing to fall back to the default backend",
            program, strerror(saved));
        spawn_set_error(err, err_size, message);
        free(program);
        return -1;
    }
    spawn_sock_dir[0] = spawn_sock_path[0] = spawn_log_path[0] = '\0';
    int dir_len = snprintf(spawn_sock_dir, sizeof(spawn_sock_dir),
                           "%s/.pgsockXXXXXX", data_dir);
    if (dir_len < 0 || (size_t)dir_len >= sizeof(spawn_sock_dir)) {
        spawn_set_error(err, err_size, "Spawn-child prototype: socket directory path too long");
        free(program);
        return -1;
    }
    if (!mkdtemp(spawn_sock_dir)) {
        int saved = errno;
        snprintf(message, sizeof(message),
            "Spawn-child prototype: cannot create private socket directory under data directory: %s",
            strerror(saved));
        spawn_set_error(err, err_size, message);
        free(program);
        return -1;
    }
    snprintf(spawn_sock_path, sizeof(spawn_sock_path), "%s/.s.PGSQL.5432", spawn_sock_dir);
    snprintf(spawn_log_path, sizeof(spawn_log_path), "%s/postmaster.log", spawn_sock_dir);
    int log_fd = open(spawn_log_path, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
    if (log_fd < 0) {
        int saved = errno;
        snprintf(message, sizeof(message),
            "Spawn-child prototype: cannot create postmaster log file: %s", strerror(saved));
        spawn_set_error(err, err_size, message);
        spawn_cleanup_sockdir();
        free(program);
        return -1;
    }
    /* Session defaults must match the embedded --single startup (see
     * open_engine below): the typed interval decoder accepts only
     * ISO-8601 interval text, which PostgreSQL returns only under
     * intervalstyle=iso_8601; the stock default (postgres) made every
     * gated typed interval read fail. This sets the child postmaster's
     * startup default only; a later per-session SET still overrides. */
    char *args[] = {
        program, "-D", (char *)data_dir, "-k", spawn_sock_dir,
        "-c", "listen_addresses=",
        "-c", "max_connections=8",
        "-c", "shared_memory_type=mmap",
        "-c", "dynamic_shared_memory_type=mmap",
        "-c", "intervalstyle=iso_8601",
        NULL
    };
    /* #98 S2 attempt 3: the child postmaster must resolve the SAME
     * stage's libpginline.so when a backend dlopens a consumer
     * extension linked against the provider (consumer_fixture.so
     * DT_NEEDED). The provider directory is derived from this very
     * library's loaded path (dladdr) -- never a search path guess --
     * and prepended to any inherited LD_LIBRARY_PATH. The data
     * directory is exported for the staged-identity dfmgr guard in
     * the child (native/patches/0008). Both are published in the REAL
     * environment via spawn_host_setenv (__real_setenv) worker-side before
     * fork, so the exec'd child inherits them; a plain setenv would land
     * in the wrapped private worker list and never reach the child. */
    {
        Dl_info info;
        if (dladdr((void *)spawn_child_start, &info) && info.dli_fname &&
            strrchr(info.dli_fname, '/')) {
            char libpath[1200];
            const char *slash = strrchr(info.dli_fname, '/');
            size_t dir_len = (size_t)(slash - info.dli_fname);
            const char *old = spawn_host_getenv("LD_LIBRARY_PATH");
            if (dir_len && dir_len < sizeof(libpath)) {
                if (old && *old)
                    snprintf(libpath, sizeof(libpath), "%.*s:%s",
                             (int)dir_len, info.dli_fname, old);
                else
                    snprintf(libpath, sizeof(libpath), "%.*s",
                             (int)dir_len, info.dli_fname);
                (void)spawn_host_setenv("LD_LIBRARY_PATH", libpath);
            }
        }
        (void)spawn_host_setenv("PGINLINE_DATA_DIR", data_dir);
    }
    pid_t parent_pid = getpid();
    pid_t pid = fork();
    if (pid == 0) {
        /* Child between fork and exec: async-signal-safe calls only. */
        (void)setsid();
        if (prctl(PR_SET_PDEATHSIG, SIGINT) != 0) _exit(126);
        if (getppid() != parent_pid) _exit(127);
        sigset_t empty;
        sigemptyset(&empty);
        sigprocmask(SIG_SETMASK, &empty, NULL);
        if (dup2(log_fd, STDOUT_FILENO) < 0 || dup2(log_fd, STDERR_FILENO) < 0)
            _exit(126);
        close_range(3u, UINT_MAX, 0);
        execv(program, args);
        _exit(127);
    }
    close(log_fd);
    if (pid < 0) {
        int saved = errno;
        snprintf(message, sizeof(message),
            "Spawn-child prototype: fork failed: %s", strerror(saved));
        spawn_set_error(err, err_size, message);
        spawn_cleanup_sockdir();
        free(program);
        return -1;
    }
    free(program);
    spawn_pid = pid;
    /* #98 S2: generous but bounded readiness deadline (CI load). */
    long long deadline = spawn_now_ms() + 60000;
    for (;;) {
        int status;
        pid_t rc = waitpid(pid, &status, WNOHANG);
        if (rc == pid) {
            snprintf(message, sizeof(message),
                "Spawn-child prototype: bin/postgres exited during startup (status %d); refusing to fall back to the default backend",
                status);
            spawn_set_error(err, err_size, message);
            spawn_pid = -1;
            spawn_cleanup_sockdir();
            return -1;
        }
        /* S4-C2: readiness is a completed protocol handshake, not one
         * connect. The successful connection is kept as the default
         * session's pooled connection (no throwaway probe backend). */
        int fd = -1;
        int32_t backend_pid = 0, backend_secret = 0;
        char handshake_message[512];
        handshake_message[0] = '\0';
        int handshake = spawn_handshake_once(spawn_sock_path, &fd,
                                             &backend_pid, &backend_secret,
                                             handshake_message,
                                             sizeof(handshake_message));
        if (handshake == 0) {
            if (spawn_pool_store(0, PGINLINE_DEFAULT_SESSION, fd,
                                 backend_pid, backend_secret) != 0) {
                spawn_set_error(err, err_size,
                    "Spawn-child prototype: cannot start the default session IO thread; supervised stop applied");
                (void)spawn_child_stop(NULL, 0);
                return -1;
            }
            return 0;
        }
        if (handshake == -2) {
            spawn_set_error(err, err_size,
                handshake_message[0] ? handshake_message :
                "Spawn-child prototype: startup handshake failed permanently");
            (void)spawn_child_stop(NULL, 0);
            return -1;
        }
        if (spawn_now_ms() >= deadline) {
            spawn_set_error(err, err_size,
                "Spawn-child prototype: postmaster never completed the startup handshake on its private unix socket; supervised stop applied, refusing to fall back to the default backend");
            (void)spawn_child_stop(NULL, 0);
            return -1;
        }
        spawn_sleep_ms(50);
    }
}

static int spawn_child_stop(char *err, size_t err_size)
{
    pgdiag_log("SPAWN-STOP-BEGIN", (long)spawn_pid, 0);
    /* Pooled connections close first: a racing cancel then finds no
     * slot (publishes nothing) instead of a stale pid/secret. */
    spawn_pool_close_all();
    if (spawn_pid <= 0) {
        spawn_cleanup_sockdir();
        spawn_lifetime = 0;
        return 0;
    }
    pid_t pid = spawn_pid;
    int status = 0;
    /* SIGINT to the postmaster requests fast shutdown (terminates
     * backends, checkpoints, exits); escalate to the process group. */
    (void)spawn_host_kill(pid, SIGINT);
    pgdiag_log("SPAWN-SIGINT-SENT", (long)pid, 0);
    int done = spawn_wait_ms(pid, 10000, &status);
    if (done == 0) {
        (void)spawn_host_kill(-pid, SIGTERM);
        done = spawn_wait_ms(pid, 2000, &status);
    }
    if (done == 0) {
        (void)spawn_host_kill(-pid, SIGKILL);
        pid_t rc;
        do {
            rc = waitpid(pid, &status, 0);
        } while (rc < 0 && errno == EINTR);
        done = rc == pid ? 1 : -1;
    }
    pgdiag_log("SPAWN-REAP-DONE", (long)pid, (long)status);
    spawn_pid = -1;
    spawn_lifetime = 0;
    spawn_cleanup_sockdir();
    pgdiag_log("SPAWN-STOP-END", (long)done, (long)status);
    if (done != 1) {
        spawn_set_error(err, err_size,
            "Spawn-child prototype: supervised child was not reaped");
        return -1;
    }
    return 0;
}
#else /* !__linux__ */
static int spawn_child_start(const char *data_dir, const char *runtime_dir,
                             char *err, size_t err_size)
{
    (void)data_dir; (void)runtime_dir;
    spawn_set_error(err, err_size,
        "Spawn-child prototype is gated off on this platform: no parent-death orphan mechanism in the prototype (Linux PR_SET_PDEATHSIG only); refusing to fall back to the default backend");
    return -1;
}

static int spawn_child_stop(char *err, size_t err_size)
{
    (void)err; (void)err_size;
    spawn_lifetime = 0;
    return 0;
}

static void spawn_pool_close_all(void)
{
}

int pginline_spawn_cancel(pginline_session_handle handle)
{
    (void)handle;
    return -1;
}
#endif /* __linux__ */

/* Read by pginline_cancel (cancel.c) to route gated cancels to
 * pginline_spawn_cancel instead of the in-process watermark. Always
 * false outside a gated Linux lifetime. */
int pginline_spawn_lifetime_active(void)
{
    return spawn_lifetime;
}

static int32_t open_engine(const char *data_dir, const char *runtime_dir, pginline_buffer *out)
{
    int isolate = pginline_worker_isolate(data_dir);
    if (isolate) {
        char message[256];
        snprintf(message, sizeof(message), "Cannot isolate PostgreSQL engine worker: %s", strerror(isolate));
        return fail(out, PGINLINE_ISOLATION_FAILED, message);
    }
#ifdef __linux__
    /* Record staged-extension identity roots before backend start (step A,
     * Linux only); macOS records its roots in its worker isolate. */
    if (pginline_set_staged_extension_roots(data_dir, runtime_dir) != 0)
        return fail(out, PGINLINE_OUT_OF_MEMORY, "Cannot record staged extension roots");
#endif
#ifdef _WIN32
    /* Record staged-extension identity roots before backend start (step C,
     * Windows only); the win loader gates LoadLibrary on canonical pkglib
     * plus the tracking record. Cleared by the Windows worker release. */
    if (pginline_win_loader_set_staged_roots(data_dir, runtime_dir) != 0)
        return fail(out, PGINLINE_OUT_OF_MEMORY, "Cannot record staged extension roots");
#endif
    pginline_clear_diagnostics();
    pginline_install_diagnostics();
    if (spawn_prototype_enabled()) {
        /* Gated prototype lifetime: supervised child only. Any failure
         * is an explicit startup failure; there is no fallback to the
         * --single path below in this branch. */
        char message[512];
        message[0] = '\0';
        if (spawn_child_start(data_dir, runtime_dir, message, sizeof(message)) != 0)
            return fail(out, PGINLINE_STARTUP_FAILED,
                message[0] ? message : "Spawn-child prototype start failed");
        spawn_lifetime = 1;
        return PGINLINE_OK;
    }
#ifdef _WIN32
    const char *program_suffix = "/bin/postgres.exe";
#else
    const char *program_suffix = "/bin/postgres";
#endif
    size_t path_len = strlen(runtime_dir) + strlen(program_suffix) + 1;
    char *program = malloc(path_len);
    if (!program) return fail(out, PGINLINE_OUT_OF_MEMORY, "Cannot allocate program path");
    snprintf(program, path_len, "%s%s", runtime_dir, program_suffix);
    if (pginline_set_runtime_path(program) != 0) {
        free(program);
        return fail(out, PGINLINE_INVALID_ARGUMENT, "PostgreSQL runtime path exceeds MAXPGPATH");
    }
    const char *args[] = {
        program, "--single", "-O", "-j",
        "-c", "search_path=public", "-c", "exit_on_error=false",
        "-c", "log_checkpoints=false", "-c", "log_min_messages=error",
        "-c", "timezone=UTC", "-c", "log_timezone=UTC",
        "-c", "datestyle=ISO, YMD", "-c", "intervalstyle=iso_8601",
        "-c", "bytea_output=hex", "-c", "extra_float_digits=3",
        "-c", "update_process_title=off", "-c", "max_worker_processes=0",
#ifdef _WIN32
        "-c", "huge_pages=off",
#endif
#ifdef __APPLE__
        "-c", "dynamic_shared_memory_type=mmap",
#endif
        "-c", "max_parallel_workers=0", "-c", "max_parallel_workers_per_gather=0",
        "-c", "max_parallel_maintenance_workers=0", "-D", data_dir, "postgres"
    };
    int argc = (int)(sizeof(args) / sizeof(args[0]));
    for (int i = 0; i < argc; ++i) {
        backend_argv[i] = strdup(args[i]);
        if (!backend_argv[i]) {
            free(program);
            return fail(out, PGINLINE_OUT_OF_MEMORY, "Cannot allocate PostgreSQL startup arguments");
        }
    }
    free(program); backend_argv[argc] = NULL;
    /* PGINLINE_DATA_DIR is the dfmgr product marker (native/patches/0008):
     * the gated spawn child receives it through the real environment in
     * spawn_child_start; the embedded backend receives it here through
     * the worker-private environment (its getenv is wrapped). Stock
     * initdb sets PGDATA itself but never this variable, so its absence
     * reliably marks a non-product process where the guard is inactive. */
    if (pginline_env_set("PGDATA", data_dir) ||
        pginline_env_set("PGINLINE_DATA_DIR", data_dir) ||
        pginline_env_set("PGUSER", "postgres") ||
        pginline_env_set("PGDATABASE", "postgres") || pginline_env_set("TZ", "UTC") ||
        pginline_env_set("PGTZ", "UTC") || pginline_env_set("PGCLIENTENCODING", "UTF8") ||
        pginline_env_set("LANG", "C"))
        return fail(out, PGINLINE_OUT_OF_MEMORY, "Cannot initialize private PostgreSQL environment");
    pgl_native_setup();
    /* Managed request IDs restart per lifetime; restart the monotonic
     * cancel watermark and clear stale interrupt flags with it. */
    pginline_cancel_reset();
    pgl_set_popen_fn(deny_program);
    pgl_set_rw_cbs(receive_bytes, send_bytes);
    pgl_setPGliteActive(1);
    int rc = pgl_native_call(startup_call, argc, backend_argv);
    end_exchange();
    if (rc != CALL_OK)
        return engine_fail(out, PGINLINE_STARTUP_FAILED,
            "PostgreSQL startup failed: check data directory, PG_VERSION and configuration");
    return PGINLINE_OK;
}

#if defined(__linux__) && !defined(_WIN32)
/* Mark one pooled slot poisoned and drop its fd. The caller holds the
 * slot lock (#98 S2 lock order slot -> pool), so no concurrent
 * exchange on this connection can be mid-framing when the fd closes.
 * The slot stays used+poisoned so later lookups reject explicitly
 * instead of silently reconnecting onto a different backend. */
static void gated_poison_slot_locked(int slot, pginline_session_handle handle)
{
    pginline_mutex_lock(&spawn_pool_lock);
    if (spawn_pool[slot].used && spawn_pool[slot].handle == handle) {
        spawn_pool[slot].poisoned = 1;
        if (spawn_pool[slot].fd >= 0)
            close(spawn_pool[slot].fd);
        spawn_pool[slot].fd = -1;
    }
    pginline_mutex_unlock(&spawn_pool_lock);
}

/* Poison every pooled slot (#88 S6-C2): the supervised postmaster
 * itself exited, so no session connection can be trusted any more.
 * Every later gated exchange/alloc then rejects explicitly on its own
 * slot; nothing reconnects and nothing falls back to a default.
 * Each slot's IO thread is left running (idle) -- only its fd drops;
 * an in-flight exchange is waited out first (io_inflight clears only
 * after the submitter consumed the result) so no fd closes
 * mid-framing. Lock order slot -> pool. */
static void gated_poison_all_slots(void)
{
    for (int i = 0; i < SPAWN_POOL_USABLE; ++i) {
        pginline_mutex_lock(&spawn_slot_locks[i]);
        while (spawn_pool[i].io_inflight)
            pginline_cond_wait(&spawn_slot_changed[i], &spawn_slot_locks[i]);
        pginline_mutex_lock(&spawn_pool_lock);
        if (spawn_pool[i].used) {
            spawn_pool[i].poisoned = 1;
            if (spawn_pool[i].fd >= 0)
                close(spawn_pool[i].fd);
            spawn_pool[i].fd = -1;
        }
        pginline_mutex_unlock(&spawn_pool_lock);
        pginline_mutex_unlock(&spawn_slot_locks[i]);
    }
}

/* Parameterized twin of response_ready_at_end for the per-request
 * gated buffer (#98 S2): exactly one terminal ReadyForQuery at the
 * very end, I/T/E status byte. */
static int gated_response_ready_at_end(const uint8_t *data, size_t size)
{
    size_t pos = 0;
    while (size - pos >= 5) {
        const uint8_t *p = data + pos + 1;
        uint32_t n = ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
                     ((uint32_t)p[2] << 8) | p[3];
        if (n < 4 || n > size - pos - 1)
            return 0;
        if (data[pos] == 'Z')
            return n == 5 && size - pos == 6 &&
                   (p[4] == 'I' || p[4] == 'T' || p[4] == 'E');
        pos += 1 + n;
    }
    return 0;
}

/* One gated socket exchange, executed ONLY on the slot's IO thread
 * (worker-context fd table, see spawn_pool_store). Forwards the
 * managed wire bytes verbatim over the handle's own connection and
 * reads the framed response through its single ReadyForQuery into a
 * per-request bounded buffer (never the in-process worker's global
 * buffer). Failure points that tear the connection set *poison so
 * the IO thread poisons exactly this slot after the framing loop;
 * status codes/messages are byte-identical to the attempt-1
 * calling-thread version. No locks are taken here. */
static int32_t gated_socket_exchange(int fd, const uint8_t *input,
                                     size_t length, pginline_buffer *out,
                                     int *poison)
{
    uint8_t *buffer = NULL;
    size_t buffer_size = 0, buffer_capacity = 0;
    int32_t rc;
    *poison = 0;
    if (spawn_send_exact(fd, input, length) != 0) {
        *poison = 1;
        return fail(out, PGINLINE_ENGINE_FAILED,
            "Spawn-child session connection failed while sending the request");
    }
    for (;;) {
        uint8_t header[5];
        if (spawn_recv_exact(fd, header, sizeof(header)) != 0) {
            *poison = 1;
            free(buffer);
            return fail(out, PGINLINE_ENGINE_FAILED,
                "Spawn-child session connection closed before ReadyForQuery");
        }
        uint32_t size = spawn_read_be32(header + 1);
        size_t message_size = (size_t)size + 1;
        if (size < 4 || message_size > SPAWN_RESPONSE_LIMIT ||
            buffer_size + message_size > SPAWN_RESPONSE_LIMIT) {
            *poison = 1;
            free(buffer);
            return fail(out, PGINLINE_RESPONSE_LIMIT,
                "Spawn-child session response exceeded framing or 16 MiB buffer limit");
        }
        size_t required = buffer_size + message_size;
        if (required > buffer_capacity) {
            size_t capacity = buffer_capacity ? buffer_capacity : 4096;
            while (capacity < required)
                capacity *= 2;
            uint8_t *grown = realloc(buffer, capacity);
            if (!grown) {
                *poison = 1;
                free(buffer);
                return fail(out, PGINLINE_OUT_OF_MEMORY,
                    "Cannot allocate spawn-child session response buffer");
            }
            buffer = grown;
            buffer_capacity = capacity;
        }
        memcpy(buffer + buffer_size, header, sizeof(header));
        if (size > 4 &&
            spawn_recv_exact(fd, buffer + buffer_size + 5, size - 4) != 0) {
            *poison = 1;
            free(buffer);
            return fail(out, PGINLINE_ENGINE_FAILED,
                "Spawn-child session connection closed inside a response message");
        }
        int terminal = header[0] == 'Z';
        buffer_size += message_size;
        if (terminal) break;
    }
    if (!gated_response_ready_at_end(buffer, buffer_size)) {
        *poison = 1;
        free(buffer);
        return fail(out, PGINLINE_ENGINE_FAILED,
            "Spawn-child session response lacks a single terminal ReadyForQuery");
    }
    rc = buffer_copy(out, buffer, buffer_size);
    free(buffer);
    return rc;
}

/* One gated streaming/COPY exchange on the slot IO thread (#98 S2
 * attempt 3): send the request, then pump response frames into the
 * shared stream ring for the submitter's writer callback. For
 * COPY FROM, after the CopyInResponse frame is published the IO
 * thread pulls demand frames through the same copy_need_input
 * protocol the embedded pump uses (submitter fills copy_frame,
 * this thread sends it), so no source byte is read before the
 * backend has begun the copy -- and the binary format/count backstop
 * below is checked at CopyInResponse before the first demand. If
 * publishing fails (writer callback rejected), remaining frames are
 * drained and discarded until ReadyForQuery so the connection stays
 * synchronized. Status codes/messages mirror the buffered path. */
static int32_t gated_stream_exchange(int fd, const uint8_t *input,
                                     size_t length, pginline_buffer *out,
                                     uint8_t *ready_out, int copy_mode,
                                     int expect_binary, int expected_columns,
                                     int *poison)
{
    uint8_t chunk[64u * 1024u];
    int discard = 0;
    int input_phase_done = (copy_mode != 1);
    *poison = 0;
    *ready_out = 0;
    if (spawn_send_exact(fd, input, length) != 0) {
        *poison = 1;
        finish_ring();
        return fail(out, PGINLINE_ENGINE_FAILED,
            "Spawn-child session connection failed while sending the request");
    }
    for (;;) {
        uint8_t header[5];
        if (spawn_recv_exact(fd, header, sizeof(header)) != 0) {
            *poison = 1;
            finish_ring();
            return fail(out, PGINLINE_ENGINE_FAILED,
                "Spawn-child session connection closed before ReadyForQuery");
        }
        uint32_t size = spawn_read_be32(header + 1);
        if (size < 4 || size > 0x7fffffffu) {
            *poison = 1;
            finish_ring();
            return fail(out, PGINLINE_ENGINE_FAILED,
                "Spawn-child session response lacks a single terminal ReadyForQuery");
        }
        size_t remaining = (size_t)size - 4;
        if (!discard && publish_stream(header, sizeof(header)) != 0)
            discard = 1;
        /* CopyInResponse is small (3 + 2*ncols bytes): capture it
         * whole for the format/count backstop before demanding input. */
        uint8_t *copyin = NULL;
        if (header[0] == 'G' && remaining <= 128u * 1024u) {
            copyin = malloc(remaining ? remaining : 1);
            if (!copyin) {
                *poison = 1;
                finish_ring();
                return fail(out, PGINLINE_OUT_OF_MEMORY,
                    "Cannot allocate spawn-child session response buffer");
            }
            if (remaining && spawn_recv_exact(fd, copyin, remaining) != 0) {
                free(copyin);
                *poison = 1;
                finish_ring();
                return fail(out, PGINLINE_ENGINE_FAILED,
                    "Spawn-child session connection closed inside a response message");
            }
            if (!discard && publish_stream(copyin, remaining) != 0)
                discard = 1;
            remaining = 0;
        }
        uint8_t first_body_byte = 0;
        size_t body_seen = 0;
        while (remaining) {
            size_t want = remaining < sizeof(chunk) ? remaining : sizeof(chunk);
            if (spawn_recv_exact(fd, chunk, want) != 0) {
                free(copyin);
                *poison = 1;
                finish_ring();
                return fail(out, PGINLINE_ENGINE_FAILED,
                    "Spawn-child session connection closed inside a response message");
            }
            if (!body_seen) {
                first_body_byte = chunk[0];
                body_seen = 1;
            }
            if (!discard && publish_stream(chunk, want) != 0)
                discard = 1;
            remaining -= want;
        }
        int terminal = header[0] == 'Z';
        if (terminal && copyin == NULL && size >= 5) {
            /* first_body_byte captured above from chunk path. */
        }
        if (copyin != NULL) {
            first_body_byte = copyin[0];
            body_seen = 1;
        }
        if (terminal) {
            free(copyin);
            finish_ring();
            if (size != 5 ||
                (first_body_byte != 'I' && first_body_byte != 'T' && first_body_byte != 'E')) {
                *poison = 1;
                return fail(out, PGINLINE_ENGINE_FAILED,
                    "Spawn-child session response lacks a single terminal ReadyForQuery");
            }
            *ready_out = first_body_byte;
            return PGINLINE_OK;
        }
        if (header[0] == 'G' && copy_mode == 1 && !input_phase_done) {
            input_phase_done = 1;
            int backstop_fail = 0;
            if (copyin != NULL && size >= 7) {
                int format = copyin[0];
                int columns = ((int)copyin[1] << 8) | copyin[2];
                if (expect_binary && (format != 1 || columns != expected_columns))
                    backstop_fail = 1;
            }
            free(copyin);
            copyin = NULL;
            if (backstop_fail) {
                static const char message[] =
                    "binary COPY format or column count mismatch";
                uint8_t frame[5 + sizeof(message)];
                frame[0] = 'f';
                memcpy(frame + 5, message, sizeof(message));
                put_u32(frame + 1, (uint32_t)sizeof(message) + 4);
                if (spawn_send_exact(fd, frame, sizeof(frame)) != 0) {
                    *poison = 1;
                    finish_ring();
                    return fail(out, PGINLINE_ENGINE_FAILED,
                        "Spawn-child session connection failed while sending the request");
                }
                discard = 0; /* publish the coming ErrorResponse+Z */
                continue;
            }
            /* Demand-driven input: mirror receive_copy's wait on the
             * submitter-filled copy_frame. */
            for (;;) {
                pginline_mutex_lock(&stream_lock);
                copy_need_input = true;
                pginline_cond_broadcast(&stream_changed);
                while (copy_need_input && !ring_failed)
                    pginline_cond_wait(&stream_changed, &stream_lock);
                int failed = ring_failed != 0;
                size_t frame_size = copy_frame_size;
                int frame_kind = frame_size ? copy_frame[0] : 'c';
                pginline_mutex_unlock(&stream_lock);
                if (failed) {
                    static const char message[] = "PgInline COPY source aborted";
                    uint8_t frame[5 + sizeof(message)];
                    frame[0] = 'f';
                    memcpy(frame + 5, message, sizeof(message));
                    put_u32(frame + 1, (uint32_t)sizeof(message) + 4);
                    (void)spawn_send_exact(fd, frame, sizeof(frame));
                    discard = 0;
                    break;
                }
                if (spawn_send_exact(fd, copy_frame, frame_size) != 0) {
                    *poison = 1;
                    finish_ring();
                    return fail(out, PGINLINE_ENGINE_FAILED,
                        "Spawn-child session connection failed while sending the request");
                }
                if (frame_kind == 'c' || frame_kind == 'f')
                    break;
            }
            continue;
        }
        free(copyin);
    }
}

/* Per-slot IO thread main: created by the worker thread (sharing its
 * private fd table), serves exactly one connection's exchange queue.
 * The thread only touches the slot fd (in its own inherited table)
 * and, on connection-tearing failures, poisons its slot under the
 * slot lock. Exits when stopping is flagged with no job pending. */
static void *gated_io_thread_main(void *argument)
{
    int slot = *(const int *)argument;
    for (;;) {
        pginline_mutex_lock(&spawn_slot_locks[slot]);
        while (!spawn_pool[slot].io_job_ready && !spawn_pool[slot].io_stopping)
            pginline_cond_wait(&spawn_slot_changed[slot],
                               &spawn_slot_locks[slot]);
        if (spawn_pool[slot].io_stopping && !spawn_pool[slot].io_job_ready) {
            pginline_mutex_unlock(&spawn_slot_locks[slot]);
            return NULL;
        }
        spawn_pool[slot].io_busy = 1;
        spawn_pool[slot].io_job_ready = 0;
        int fd = spawn_pool[slot].io_fd;
        const uint8_t *input = spawn_pool[slot].io_input;
        size_t length = spawn_pool[slot].io_length;
        pginline_buffer *out = spawn_pool[slot].io_out;
        pginline_session_handle handle = spawn_pool[slot].io_handle;
        int streaming = spawn_pool[slot].io_streaming;
        int copy_mode = spawn_pool[slot].io_copy_mode;
        int expect_binary = spawn_pool[slot].io_expect_binary;
        int expected_columns = spawn_pool[slot].io_expected_columns;
        pginline_mutex_unlock(&spawn_slot_locks[slot]);
        int poison = 0;
        uint8_t ready = 0;
        int32_t rc = streaming
            ? gated_stream_exchange(fd, input, length, out, &ready, copy_mode,
                                    expect_binary, expected_columns, &poison)
            : gated_socket_exchange(fd, input, length, out, &poison);
        pginline_mutex_lock(&spawn_slot_locks[slot]);
        if (poison)
            gated_poison_slot_locked(slot, handle);
        spawn_pool[slot].io_result = rc;
        spawn_pool[slot].io_ready = ready;
        spawn_pool[slot].io_busy = 0;
        spawn_pool[slot].io_job_done = 1;
        pginline_cond_broadcast(&spawn_slot_changed[slot]);
        pginline_mutex_unlock(&spawn_slot_locks[slot]);
    }
}

/* Gated exchange submission (#98 S2 attempt 2): any calling thread
 * enqueues exactly one exchange to the slot's worker-context IO
 * thread and waits for its result. Per-connection order is the slot
 * queue order (managed per-session serialization makes this the
 * submission order for gated sessions); independent slots proceed
 * concurrently on their own IO threads/backends. Binary result bytes
 * and ErrorResponse pass through transparently; the ReadyForQuery
 * status byte stays the transaction-state source.
 * Unknown/released/poisoned handles reject before any byte is sent. */
static int32_t gated_exchange_engine(const uint8_t *input, size_t length,
                                     pginline_session_handle handle,
                                     pginline_buffer *out)
{
    int slot = -1;
    pginline_mutex_lock(&spawn_pool_lock);
    for (int i = 0; i < SPAWN_POOL_USABLE; ++i) {
        if (spawn_pool[i].used && spawn_pool[i].handle == handle) {
            slot = i;
            break;
        }
    }
    pginline_mutex_unlock(&spawn_pool_lock);
    /* Engine-level loss (#88 S6-C2): a dead postmaster was reaped by
     * the check; poison every slot so all sessions fail closed on
     * their next operation instead of discovering EOF one by one --
     * and never silently reuse a default backend. The exchange ends
     * here with an explicit error, it cannot hang on the socket. */
    if (spawn_child_exited()) {
        gated_poison_all_slots();
        return fail(out, PGINLINE_ENGINE_FAILED,
            "Spawn-child postmaster exited; all session connections are poisoned, refusing to fall back to the default backend");
    }
    if (slot < 0)
        return fail(out, PGINLINE_INVALID_ARGUMENT,
            "Unknown or released spawn-child session handle; rejecting before sending");
    pginline_mutex_lock(&spawn_slot_locks[slot]);
    /* Queue behind any exchange already submitted on this connection. */
    while (spawn_pool[slot].io_inflight && !spawn_pool[slot].io_stopping)
        pginline_cond_wait(&spawn_slot_changed[slot], &spawn_slot_locks[slot]);
    int fd = -1;
    int poisoned = 0;
    int valid = 0;
    int stopping = spawn_pool[slot].io_stopping;
    pginline_mutex_lock(&spawn_pool_lock);
    if (spawn_pool[slot].used && spawn_pool[slot].handle == handle) {
        fd = spawn_pool[slot].fd;
        poisoned = spawn_pool[slot].poisoned;
        valid = 1;
    }
    pginline_mutex_unlock(&spawn_pool_lock);
    if (!valid) {
        pginline_mutex_unlock(&spawn_slot_locks[slot]);
        return fail(out, PGINLINE_INVALID_ARGUMENT,
            "Unknown or released spawn-child session handle; rejecting before sending");
    }
    if (stopping || poisoned || fd < 0) {
        /* Slot-scoped status (#88 S6-C1/C2): this slot is already
         * poisoned (or its IO thread is stopping at free/close);
         * the managed layer faults only this session for
         * PGINLINE_ENGINE_FAILED, so the reuse reject must not use
         * the engine-scoped PGINLINE_INVALID_STATE. */
        pginline_mutex_unlock(&spawn_slot_locks[slot]);
        return fail(out, PGINLINE_ENGINE_FAILED,
            "Spawn-child session connection is poisoned; refusing to reuse or reconnect it");
    }
    spawn_pool[slot].io_inflight = 1;
    spawn_pool[slot].io_job_ready = 1;
    spawn_pool[slot].io_job_done = 0;
    spawn_pool[slot].io_fd = fd;
    spawn_pool[slot].io_input = input;
    spawn_pool[slot].io_length = length;
    spawn_pool[slot].io_out = out;
    spawn_pool[slot].io_handle = handle;
    pginline_cond_broadcast(&spawn_slot_changed[slot]);
    while (!spawn_pool[slot].io_job_done)
        pginline_cond_wait(&spawn_slot_changed[slot], &spawn_slot_locks[slot]);
    int32_t rc = spawn_pool[slot].io_result;
    spawn_pool[slot].io_inflight = 0;
    spawn_pool[slot].io_job_done = 0;
    pginline_cond_broadcast(&spawn_slot_changed[slot]);
    pginline_mutex_unlock(&spawn_slot_locks[slot]);
    return rc;
}

static int32_t gated_alloc_engine(pginline_session_handle handle,
                                  pginline_buffer *out)
{
    if (!spawn_lifetime)
        return fail(out, PGINLINE_INVALID_STATE,
            "Spawn-child lifetime is not active");
    char message[512];
    message[0] = '\0';
    int32_t rc = spawn_pool_add(handle, message, sizeof(message));
    if (rc != PGINLINE_OK)
        return fail(out, rc,
            message[0] ? message : "Spawn-child session allocation failed");
    return PGINLINE_OK;
}

static int32_t gated_free_engine(pginline_session_handle handle,
                                 pginline_buffer *out)
{
    int slot = -1;
    pginline_mutex_lock(&spawn_pool_lock);
    for (int i = 0; i < SPAWN_POOL_USABLE; ++i) {
        if (spawn_pool[i].used && spawn_pool[i].handle == handle) {
            slot = i;
            break;
        }
    }
    pginline_mutex_unlock(&spawn_pool_lock);
    if (slot < 0)
        return fail(out, PGINLINE_INVALID_ARGUMENT,
            "Unknown or already released spawn-child session handle");
    /* #98 S2 attempt 2: stop+join the slot IO thread first (waits
     * out any in-flight exchange), so no thread can be mid-framing
     * when the fd closes, and the thread is joined in the worker
     * context that created it. Only then close+clear under the locks
     * (slot -> pool order). */
    gated_slot_stop_io(slot);
    pginline_mutex_lock(&spawn_slot_locks[slot]);
    pginline_mutex_lock(&spawn_pool_lock);
    if (!spawn_pool[slot].used || spawn_pool[slot].handle != handle) {
        pginline_mutex_unlock(&spawn_pool_lock);
        pginline_mutex_unlock(&spawn_slot_locks[slot]);
        return fail(out, PGINLINE_INVALID_ARGUMENT,
            "Unknown or already released spawn-child session handle");
    }
    if (spawn_pool[slot].fd >= 0)
        close(spawn_pool[slot].fd);
    memset(&spawn_pool[slot], 0, sizeof(spawn_pool[slot]));
    spawn_pool[slot].fd = -1;
    pginline_mutex_unlock(&spawn_pool_lock);
    pginline_mutex_unlock(&spawn_slot_locks[slot]);
    return PGINLINE_OK;
}
#else
static int32_t gated_exchange_engine(const uint8_t *input, size_t length,
                                     pginline_session_handle handle,
                                     pginline_buffer *out)
{
    (void)input; (void)length; (void)handle;
    return fail(out, PGINLINE_INVALID_STATE,
        "Spawn-child socket transport is not available on this platform");
}

static int32_t gated_alloc_engine(pginline_session_handle handle,
                                  pginline_buffer *out)
{
    (void)handle;
    return fail(out, PGINLINE_INVALID_STATE,
        "Spawn-child socket transport is not available on this platform");
}

static int32_t gated_free_engine(pginline_session_handle handle,
                                 pginline_buffer *out)
{
    (void)handle;
    return fail(out, PGINLINE_INVALID_STATE,
        "Spawn-child socket transport is not available on this platform");
}
#endif /* __linux__ */

static int32_t exchange_engine(const uint8_t *input, size_t length,
                               uint64_t request_id, bool batch_guard, pginline_write_callback writer,
                               pginline_read_callback reader, int copy_mode,
                               const uint32_t *types, int type_count,
                               uint8_t *ready, pginline_buffer *out)
{
    pginline_clear_diagnostics();
    stream_writer = writer;
    begin_exchange(input, length);
    pginline_batch_guard = batch_guard;
    pginline_copy_mode = copy_mode;
    pginline_copy_entered = pginline_copy_input_started = false;
    pginline_copy_types = types; pginline_copy_type_count = type_count;
    copy_reader = reader;
    pginline_cancel_begin(request_id);
    int rc = pgl_native_call(query_call, 0, NULL);
    pginline_cancel_end();
    pginline_batch_guard = false;
    pginline_copy_mode = 0;
    pginline_copy_entered = pginline_copy_input_started = false;
    pginline_copy_types = NULL; pginline_copy_type_count = -1;
    copy_reader = NULL;
    end_exchange();
    stream_writer = NULL;
    if (rc == CALL_LIMIT)
        return fail(out, PGINLINE_RESPONSE_LIMIT, "PostgreSQL response exceeded the 16 MiB buffer limit");
    if (stream_invalid)
        return fail(out, PGINLINE_ENGINE_FAILED, "PostgreSQL streaming callback or response framing failed");
    if (rc != CALL_OK)
        return engine_fail(out, PGINLINE_ENGINE_FAILED, "PostgreSQL engine failed during request execution");
    if (writer) {
        if (!stream_ready || stream_remaining || stream_header_size || ignore_till_sync)
            return fail(out, PGINLINE_ENGINE_FAILED, "Stream lacks a single terminal ReadyForQuery");
        *ready = stream_ready;
        return PGINLINE_OK;
    }
    if (!response_ready_at_end() || ignore_till_sync)
        return fail(out, PGINLINE_ENGINE_FAILED, "PostgreSQL response lacks a single terminal ReadyForQuery or remains out of sync");
    return buffer_copy(out, response, response_size);
}

static int32_t close_engine(pginline_buffer *out)
{
    pgdiag_log("CLOSE-ENGINE-BEGIN", spawn_lifetime ? 1 : 0, 0);
    if (spawn_lifetime) {
        /* No in-process backend was ever started in a gated lifetime;
         * supervised stop + reap is the whole shutdown. */
        char message[512];
        message[0] = '\0';
        int stopped = spawn_child_stop(message, sizeof(message));
        pgdiag_log("CLOSE-ENGINE-SPAWN-STOPPED", stopped, 0);
        free(response); response = NULL; response_capacity = response_size = 0;
        return stopped == 0 ? PGINLINE_OK :
            fail(out, PGINLINE_ENGINE_FAILED,
                 message[0] ? message : "Spawn-child prototype supervised stop failed");
    }
    pginline_clear_diagnostics();
    int rc = pgl_native_call(close_call, 0, NULL);
    end_exchange();
    free(response); response = NULL; response_capacity = response_size = 0;
    return rc == CALL_OK ? PGINLINE_OK :
        engine_fail(out, PGINLINE_ENGINE_FAILED, "PostgreSQL shutdown failed");
}

/* One synchronous slot, serialized API callers. PG globals and jump buffers
 * never leave this native thread, so the in-process (--single) backend
 * stays single-threaded. Gated-lifetime connections (#88 S3+) are pure
 * socket I/O over independent connections and, since #98 S2, are
 * serviced concurrently by per-slot IO threads spawned BY this worker
 * (sharing its private fd table; see spawn_pool_store); this worker
 * still owns open/close/alloc/free and the supervised-postmaster
 * lifecycle, and spawns/joins those IO threads. There is still exactly
 * one engine lifetime and no intra-backend concurrency. */
enum operation { OP_OPEN, OP_EXCHANGE, OP_CLOSE, OP_STOP,
                 OP_ALLOC_SESSION, OP_FREE_SESSION };
struct request {
    enum operation op;
    pginline_session_handle session_handle;
    const char *data_dir, *runtime_dir;
    const uint8_t *input;
    size_t length;
    uint64_t request_id;
    bool batch_guard;
    pginline_write_callback writer;
    pginline_read_callback reader;
    int copy_mode;
    const uint32_t *types;
    int type_count;
    void *context;
    uint8_t *ready;
    pginline_buffer *out;
    int32_t result;
};
static pginline_thread worker;
static pginline_mutex api_lock = PGINLINE_MUTEX_INIT;
static pginline_mutex work_lock = PGINLINE_MUTEX_INIT;
static pginline_cond work_changed = PGINLINE_COND_INIT;
static struct request slot;
static bool pending, finished, worker_created;
/* state: 0 reusable (never started or cleanly closed), 1 active,
 * 2 consumed/poisoned; protected by api_lock. */

static int release_bridge_resources(void)
{
    /* #88 S6-C2/C3: every worker-stop path (healthy OP_CLOSE, poisoned
     * OP_STOP after a transport error, failed OP_OPEN) must reach the
     * supervised stop ladder -- pool connections closed first by the
     * stop itself, then SIGINT/SIGTERM/SIGKILL to the group, reap, and
     * socket-directory removal. Previously OP_STOP only closed the
     * pool, leaving the child to the PDEATHSIG backstop with no reap
     * and no socketdir cleanup. Idempotent after a healthy close: the
     * pid is already -1 and the socket directory already removed. */
    pgdiag_log("RELEASE-BEGIN", 0, 0);
    (void)spawn_child_stop(NULL, 0);
    spawn_pool_close_all();
    end_exchange();
    free(response);
    response = NULL;
    response_size = response_capacity = 0;
    for (size_t i = 0; i < sizeof(backend_argv) / sizeof(backend_argv[0]); ++i) {
        free(backend_argv[i]);
        backend_argv[i] = NULL;
    }
    pgdiag_log("WORKER-RELEASE-BEGIN", 0, 0);
    int wr = pginline_worker_release();
    pgdiag_log("RELEASE-END", wr, 0);
    return wr;
}

/* Do not attempt to reinitialize stale PostgreSQL globals. This cleanup
 * releases bridge-owned resources and the private kernel descriptor table;
 * unrecoverable PG state is deliberately never reentered. */
static void *worker_main(void *unused)
{
    (void)unused;
    pginline_mutex_lock(&work_lock);
    for (;;) {
        while (!pending) pginline_cond_wait(&work_changed, &work_lock);
        struct request req = slot;
        pending = false;
        pginline_mutex_unlock(&work_lock);
        int32_t rc = PGINLINE_OK;
        switch (req.op) {
            case OP_OPEN: rc = open_engine(req.data_dir, req.runtime_dir, req.out); break;
            case OP_EXCHANGE:
                if (spawn_lifetime)
                    rc = gated_exchange_engine(req.input, req.length,
                                               req.session_handle, req.out);
                else
                    rc = exchange_engine(req.input, req.length, req.request_id, req.batch_guard,
                                         req.writer, req.reader, req.copy_mode, req.types, req.type_count,
                                         req.ready, req.out);
                if (req.writer) finish_ring();
                break;
            case OP_ALLOC_SESSION:
                rc = gated_alloc_engine(req.session_handle, req.out);
                break;
            case OP_FREE_SESSION:
                rc = gated_free_engine(req.session_handle, req.out);
                break;
            case OP_CLOSE: rc = close_engine(req.out); break;
            case OP_STOP: break;
        }
        bool stop = req.op == OP_CLOSE || req.op == OP_STOP || (req.op == OP_OPEN && rc != PGINLINE_OK);
        if (stop) {
            int cleanup = release_bridge_resources();
            if (cleanup) rc = cleanup_fail(req.out, rc);
        }
        pginline_mutex_lock(&work_lock);
        slot.result = rc; finished = true; pginline_cond_broadcast(&work_changed);
        if (stop) {
            pgdiag_log("WORKER-EXIT", rc, 0);
            pginline_mutex_unlock(&work_lock);
            return NULL;
        }
    }
}

static int32_t submit(struct request req)
{
    pginline_mutex_lock(&work_lock);
    slot = req; finished = false; pending = true;
    pginline_cond_broadcast(&work_changed);
    while (!finished) pginline_cond_wait(&work_changed, &work_lock);
    int32_t result = slot.result;
    pginline_mutex_unlock(&work_lock); return result;
}
/* api_lock is held by the interop caller throughout. There is only one
 * producer (engine worker) and one consumer (this calling thread). */
static int32_t submit_stream(struct request req)
{
    pginline_mutex_lock(&stream_op_lock);
    reset_ring();
    pginline_mutex_lock(&work_lock);
    slot = req; finished = false; pending = true;
    pginline_cond_broadcast(&work_changed);
    pginline_mutex_unlock(&work_lock);

    uint8_t chunk[64u * 1024u];
    bool callback_failed = false;
    pginline_mutex_lock(&stream_lock);
    for (;;) {
        while (!ring_count && !ring_done && !copy_need_input)
            pginline_cond_wait(&stream_changed, &stream_lock);
        if (!ring_count && ring_done) break;
        if (!ring_count && copy_need_input) {
            /* The worker is blocked waiting for a complete frontend frame. */
            pginline_mutex_unlock(&stream_lock);
            int32_t got = req.reader ? req.reader(req.context, copy_frame + 5, COPY_CHUNK_SIZE) : -1;
            pginline_mutex_lock(&stream_lock);
            if (got < 0 || got > (int32_t)COPY_CHUNK_SIZE) {
                static const char message[] = "PgInline COPY source aborted";
                copy_frame[0] = 'f';
                memcpy(copy_frame + 5, message, sizeof(message));
                got = (int32_t)sizeof(message);
                copy_terminal = true;
            } else if (!got) {
                copy_frame[0] = 'c';
                copy_terminal = true;
            } else {
                copy_frame[0] = 'd';
            }
            put_u32(copy_frame + 1, (uint32_t)got + 4);
            copy_frame_size = (size_t)got + 5;
            copy_frame_offset = 0;
            copy_need_input = false;
            pginline_cond_broadcast(&stream_changed);
            continue;
        }
        size_t n = ring_count;
        if (n > sizeof(chunk)) n = sizeof(chunk);
        if (n > STREAM_RING_SIZE - ring_read) n = STREAM_RING_SIZE - ring_read;
        memcpy(chunk, stream_ring + ring_read, n);
        ring_read = (ring_read + n) % STREAM_RING_SIZE;
        ring_count -= n;
        pginline_cond_broadcast(&stream_changed);
        pginline_mutex_unlock(&stream_lock);
        int rc = req.writer(req.context, chunk, n);
        pginline_mutex_lock(&stream_lock);
        if (rc) {
            callback_failed = true;
            ring_failed = true;
            ring_count = 0;
            pginline_cond_broadcast(&stream_changed);
            while (!ring_done) pginline_cond_wait(&stream_changed, &stream_lock);
            break;
        }
    }
    pginline_mutex_unlock(&stream_lock);
    pginline_mutex_lock(&work_lock);
    while (!finished) pginline_cond_wait(&work_changed, &work_lock);
    int32_t result = slot.result;
    pginline_mutex_unlock(&work_lock);
    if (callback_failed && result == PGINLINE_OK)
        result = fail(req.out, PGINLINE_ENGINE_FAILED, "Streaming consumer rejected response bytes");
    pginline_mutex_unlock(&stream_op_lock);
    return result;
}

#if defined(__linux__) && !defined(_WIN32)
/* Gated streaming/COPY submission (#98 S2 attempt 3): identical drain
 * protocol to submit_stream, but the producer is the slot's
 * worker-context IO thread instead of the in-process worker. The
 * writer/reader callbacks run here on the calling thread, under
 * stream_op_lock (one streaming operation at a time globally; the
 * ring/copy_frame globals are single-operation state). Buffered
 * gated exchanges do not take stream_op_lock and stay concurrent.
 * Linux only: the slot pool and its IO threads exist only there. */
static int32_t submit_gated_stream(struct request req)
{
    int32_t result;
    uint8_t ready = 0;
    int slot = -1;
    pginline_mutex_lock(&spawn_pool_lock);
    for (int i = 0; i < SPAWN_POOL_USABLE; ++i) {
        if (spawn_pool[i].used && spawn_pool[i].handle == req.session_handle) {
            slot = i;
            break;
        }
    }
    pginline_mutex_unlock(&spawn_pool_lock);
    if (spawn_child_exited()) {
        gated_poison_all_slots();
        return fail(req.out, PGINLINE_ENGINE_FAILED,
            "Spawn-child postmaster exited; all session connections are poisoned, refusing to fall back to the default backend");
    }
    if (slot < 0)
        return fail(req.out, PGINLINE_INVALID_ARGUMENT,
            "Unknown or released spawn-child session handle; rejecting before sending");
    pginline_mutex_lock(&stream_op_lock);
    reset_ring();
    pginline_mutex_lock(&spawn_slot_locks[slot]);
    while (spawn_pool[slot].io_inflight && !spawn_pool[slot].io_stopping)
        pginline_cond_wait(&spawn_slot_changed[slot], &spawn_slot_locks[slot]);
    int fd = -1;
    int poisoned = 0;
    int valid = 0;
    int stopping = spawn_pool[slot].io_stopping;
    pginline_mutex_lock(&spawn_pool_lock);
    if (spawn_pool[slot].used && spawn_pool[slot].handle == req.session_handle) {
        fd = spawn_pool[slot].fd;
        poisoned = spawn_pool[slot].poisoned;
        valid = 1;
    }
    pginline_mutex_unlock(&spawn_pool_lock);
    if (!valid) {
        pginline_mutex_unlock(&spawn_slot_locks[slot]);
        pginline_mutex_unlock(&stream_op_lock);
        return fail(req.out, PGINLINE_INVALID_ARGUMENT,
            "Unknown or released spawn-child session handle; rejecting before sending");
    }
    if (stopping || poisoned || fd < 0) {
        pginline_mutex_unlock(&spawn_slot_locks[slot]);
        pginline_mutex_unlock(&stream_op_lock);
        return fail(req.out, PGINLINE_ENGINE_FAILED,
            "Spawn-child session connection is poisoned; refusing to reuse or reconnect it");
    }
    spawn_pool[slot].io_inflight = 1;
    spawn_pool[slot].io_job_ready = 1;
    spawn_pool[slot].io_job_done = 0;
    spawn_pool[slot].io_streaming = 1;
    spawn_pool[slot].io_copy_mode = req.copy_mode;
    spawn_pool[slot].io_expect_binary =
        req.copy_mode == 1 && req.type_count >= 0;
    spawn_pool[slot].io_expected_columns = req.type_count;
    spawn_pool[slot].io_fd = fd;
    spawn_pool[slot].io_input = req.input;
    spawn_pool[slot].io_length = req.length;
    spawn_pool[slot].io_out = req.out;
    spawn_pool[slot].io_handle = req.session_handle;
    pginline_cond_broadcast(&spawn_slot_changed[slot]);
    pginline_mutex_unlock(&spawn_slot_locks[slot]);

    uint8_t chunk[64u * 1024u];
    bool callback_failed = false;
    pginline_mutex_lock(&stream_lock);
    for (;;) {
        while (!ring_count && !ring_done && !copy_need_input)
            pginline_cond_wait(&stream_changed, &stream_lock);
        if (!ring_count && ring_done) break;
        if (!ring_count && copy_need_input) {
            /* The IO thread is blocked waiting for a complete frontend frame. */
            pginline_mutex_unlock(&stream_lock);
            int32_t got = req.reader ? req.reader(req.context, copy_frame + 5, COPY_CHUNK_SIZE) : -1;
            pginline_mutex_lock(&stream_lock);
            if (got < 0 || got > (int32_t)COPY_CHUNK_SIZE) {
                static const char message[] = "PgInline COPY source aborted";
                copy_frame[0] = 'f';
                memcpy(copy_frame + 5, message, sizeof(message));
                got = (int32_t)sizeof(message);
                copy_terminal = true;
            } else if (!got) {
                copy_frame[0] = 'c';
                copy_terminal = true;
            } else {
                copy_frame[0] = 'd';
            }
            put_u32(copy_frame + 1, (uint32_t)got + 4);
            copy_frame_size = (size_t)got + 5;
            copy_frame_offset = 0;
            copy_need_input = false;
            pginline_cond_broadcast(&stream_changed);
            continue;
        }
        size_t n = ring_count;
        if (n > sizeof(chunk)) n = sizeof(chunk);
        if (n > STREAM_RING_SIZE - ring_read) n = STREAM_RING_SIZE - ring_read;
        memcpy(chunk, stream_ring + ring_read, n);
        ring_read = (ring_read + n) % STREAM_RING_SIZE;
        ring_count -= n;
        pginline_cond_broadcast(&stream_changed);
        pginline_mutex_unlock(&stream_lock);
        int rc = req.writer(req.context, chunk, n);
        pginline_mutex_lock(&stream_lock);
        if (rc) {
            callback_failed = true;
            ring_failed = true;
            ring_count = 0;
            pginline_cond_broadcast(&stream_changed);
            while (!ring_done) pginline_cond_wait(&stream_changed, &stream_lock);
            break;
        }
    }
    pginline_mutex_unlock(&stream_lock);
    pginline_mutex_lock(&spawn_slot_locks[slot]);
    while (!spawn_pool[slot].io_job_done)
        pginline_cond_wait(&spawn_slot_changed[slot], &spawn_slot_locks[slot]);
    result = spawn_pool[slot].io_result;
    ready = spawn_pool[slot].io_ready;
    spawn_pool[slot].io_inflight = 0;
    spawn_pool[slot].io_job_done = 0;
    spawn_pool[slot].io_streaming = 0;
    pginline_cond_broadcast(&spawn_slot_changed[slot]);
    pginline_mutex_unlock(&spawn_slot_locks[slot]);
    pginline_mutex_unlock(&stream_op_lock);
    if (result == PGINLINE_OK && req.ready)
        *req.ready = ready;
    if (callback_failed && result == PGINLINE_OK)
        return fail(req.out, PGINLINE_ENGINE_FAILED, "Streaming consumer rejected response bytes");
    return result;
}
#else /* !__linux__ */
/* Non-Linux stub (pr-102 regression task): gated streaming/COPY stays
 * unsupported exactly as before attempt 3 -- the pre-gated rejection,
 * never a fallback to the default backend. */
static int32_t submit_gated_stream(struct request req)
{
    return fail(req.out, PGINLINE_INVALID_STATE,
        "Spawn-child gated lifetime: streaming/COPY transport is not available in the S4 foundation step; refusing to fall back to the default backend");
}
#endif /* __linux__ */

static void join_worker(void) { pginline_thread_join(worker); worker_created = false; }

static bool absolute_path(const char *path)
{
    if (!path || !*path) return false;
#ifdef _WIN32
    /* The managed Windows root bound also applies to direct ABI callers:
     * reserve room in PostgreSQL's fixed MAXPGPATH buffers. Local drive
     * paths only; no drive-relative, device or UNC fallback. */
    if (strlen(path) > 700) return false;
    return ((path[0] >= 'A' && path[0] <= 'Z') ||
            (path[0] >= 'a' && path[0] <= 'z')) &&
        path[1] == ':' && (path[2] == '/' || path[2] == '\\');
#elif defined(__APPLE__)
    /* Reserve space for PG's MAXPGPATH suffixes, as for Windows. */
    return path[0] == '/' && strlen(path) <= 700;
#else
    return path[0] == '/';
#endif
}

PGINLINE_API int32_t PGINLINE_CALL pginline_open(pginline_session_handle session_handle,
                                               const char *data_dir, const char *runtime_dir,
                                               pginline_buffer *out)
{
    pgdiag_init_once();
    if (!out) return PGINLINE_INVALID_ARGUMENT;
    *out = (pginline_buffer){0};
    /* A nonzero handle allocates one pooled connection only inside an
     * active gated lifetime (S4 foundation, no public surface yet).
     * Without the gate this S2 rejection stays byte-identical; managed
     * still rejects nonzero handles before native until S5. */
    if (session_handle != PGINLINE_DEFAULT_SESSION && !spawn_prototype_enabled())
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Non-default session handles are not supported yet");
    if (!absolute_path(data_dir) || !absolute_path(runtime_dir))
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Data and runtime paths must be absolute");
    pginline_mutex_lock(&api_lock);
    int32_t rc;
    if (session_handle != PGINLINE_DEFAULT_SESSION) {
        if (state != 1)
            rc = fail(out, PGINLINE_INVALID_STATE, "PostgreSQL engine is not usable");
        else if (!spawn_lifetime)
            rc = fail(out, PGINLINE_INVALID_ARGUMENT, "Non-default session handles are not supported yet");
        else
            rc = submit((struct request){.op = OP_ALLOC_SESSION,
                                         .session_handle = session_handle,
                                         .out = out});
    }
    else if (state) rc = fail(out, PGINLINE_INVALID_STATE, "A PostgreSQL engine lifetime is active or was not cleanly closed");
    else {
        state = 2;
        if (pginline_thread_create(&worker, worker_main, NULL))
            rc = fail(out, PGINLINE_ISOLATION_FAILED, "Cannot start PostgreSQL worker thread");
        else {
            worker_created = true;
            rc = submit((struct request){.op = OP_OPEN, .data_dir = data_dir, .runtime_dir = runtime_dir, .out = out});
            if (rc == PGINLINE_OK) state = 1;
            else join_worker();
        }
    }
    pginline_mutex_unlock(&api_lock); return rc;
}
/* Validate the complete bounded request BEFORE touching the engine. A
 * frontend exchange must end at one Sync (or be one simple Query).
 * Restrict portals to unnamed, Execute to all rows, and result format codes to
 * text (0) or binary (1): count 0 = all-text (legacy), 1 = one code for all
 * columns, N = one code per column; any other code or a truncated list rejects.
 * PostgreSQL validates SQL, parameter types/counts and actual Bind contents. */
static uint32_t read_u32(const uint8_t *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8) | p[3];
}

static int take_cstring(const uint8_t **p, const uint8_t *end)
{
    const uint8_t *z = memchr(*p, 0, (size_t)(end - *p));
    if (!z) return 0;
    *p = z + 1;
    return 1;
}

static int take_u16(const uint8_t **p, const uint8_t *end, uint16_t *value)
{
    if (end - *p < 2) return 0;
    *value = (uint16_t)(((uint16_t)(*p)[0] << 8) | (*p)[1]);
    *p += 2;
    return 1;
}

static int valid_body(uint8_t kind, const uint8_t *p, const uint8_t *end)
{
    uint16_t n, formats, code;
    switch (kind) {
        case 'P':
            if (!take_cstring(&p, end) || !take_cstring(&p, end) ||
                !take_u16(&p, end, &n)) return 0;
            return (size_t)(end - p) == (size_t)n * 4;
        case 'B':
            if (p == end || *p++ != 0 || !take_cstring(&p, end) ||
                !take_u16(&p, end, &formats)) return 0;
            for (uint32_t i = 0; i < formats; ++i)
                if (!take_u16(&p, end, &code) || code > 1) return 0;
            if (!take_u16(&p, end, &n) ||
                (formats != 0 && formats != 1 && formats != n)) return 0;
            for (uint32_t i = 0; i < n; ++i) {
                if (end - p < 4) return 0;
                uint32_t size = read_u32(p);
                p += 4;
                if (size == UINT32_MAX) continue; /* SQL NULL */
                if (size > (size_t)(end - p)) return 0;
                p += size;
            }
            if (!take_u16(&p, end, &n)) return 0;
            for (uint32_t i = 0; i < n; ++i)
                if (!take_u16(&p, end, &code) || code > 1) return 0;
            return p == end;
        case 'D':
            if (p == end) return 0;
            code = *p++;
            if (code == 'P')
                return end - p == 1 && *p == 0;
            return code == 'S' && take_cstring(&p, end) && p == end;
        case 'E':
            return end - p == 5 && *p == 0 && read_u32(p + 1) == 0;
        case 'C':
            return end - p >= 3 && *p++ == 'S' && *p != 0 &&
                   take_cstring(&p, end) && p == end;
        case 'S':
            return p == end;
        default:
            return 0;
    }
}

static int valid_request(const uint8_t *input, size_t length)
{
    if (input[0] == 'Q' || input[0] == '?') {
        if (read_u32(input + 1) != length - 1) return 0;
        if (input[0] == '?') return length == 5; /* isolated FATAL probe */
        return length >= 6 && input[length - 1] == 0 &&
               !memchr(input + 5, 0, length - 6);
    }
    char kinds[6] = {0};
    size_t count = 0, pos = 0;
    while (pos < length) {
        if (count == sizeof(kinds) - 1 || length - pos < 5) return 0;
        uint8_t kind = input[pos];
        uint32_t size = read_u32(input + pos + 1);
        if (size < 4 || size > length - pos - 1) return 0;
        const uint8_t *body = input + pos + 5;
        if (!valid_body(kind, body, input + pos + 1 + size)) return 0;
        /* Statement Describe is valid only for Prepare; portal Describe
         * is valid only for an Execute exchange. */
        if (kind == 'D' && *body != (count == 1 && kinds[0] == 'P' ? 'S' : 'P'))
            return 0;
        kinds[count++] = (char)kind;
        pos += 1 + size;
    }
    return !strcmp(kinds, "PBDES") || !strcmp(kinds, "PDS") ||
           !strcmp(kinds, "BDES") || !strcmp(kinds, "CS");
}

static int32_t exchange_request(pginline_session_handle session_handle,
                                const uint8_t *input, size_t length, uint64_t request_id,
                                bool batch_guard, pginline_write_callback writer, void *context,
                                pginline_read_callback reader, int copy_mode,
                                const uint32_t *types, int type_count,
                                uint8_t *ready, pginline_buffer *out)
{
    if (!out) return PGINLINE_INVALID_ARGUMENT;
    *out = (pginline_buffer){0};
    if (session_handle != PGINLINE_DEFAULT_SESSION && !spawn_prototype_enabled())
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Non-default session handles are not supported yet");
    if (ready) *ready = 0;
    if ((writer && !ready) || (!writer && ready))
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Invalid streaming arguments");
    if (!input || length < 5 || length > 16u * 1024u * 1024u)
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Invalid PostgreSQL request size");
    if (!valid_request(input, length))
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Invalid or unsupported PostgreSQL request sequence");
    if (copy_mode && (input[0] != 'Q' || !writer || !ready ||
        (copy_mode != 1 && copy_mode != 2) ||
        ((copy_mode == 1) != (reader != NULL)) ||
        type_count < -1 || type_count > 32767 ||
        (type_count > 0 && !types) || (copy_mode == 2 && type_count != -1)))
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Invalid COPY streaming arguments");
    if (batch_guard) {
        const uint8_t expected[] = {'P', 'B', 'D', 'E', 'S'};
        size_t pos = 0;
        for (size_t i = 0; i < sizeof(expected); ++i) {
            if (pos >= length || input[pos] != expected[i] ||
                (i == 0 && input[pos + 5] != 0) ||
                (i == 1 && (input[pos + 5] != 0 || input[pos + 6] != 0)))
                return fail(out, PGINLINE_INVALID_ARGUMENT, "Invalid guarded batch member");
            pos += 1 + read_u32(input + pos + 1);
        }
        if (pos != length)
            return fail(out, PGINLINE_INVALID_ARGUMENT, "Invalid guarded batch member");
    }
    /* #98 S2 attempt 2: a gated lifetime's buffered exchange is
     * submitted to the slot's worker-context IO thread (the only
     * thread whose fd table contains the handshake socket; see
     * spawn_pool_store) which performs the socket I/O concurrently
     * with other sessions. The calling thread only enqueues and
     * waits. The managed layer serializes per session and drains
     * gated exchanges before native close; the per-slot queue
     * preserves per-connection framing. state and spawn_lifetime
     * are plain ints published before the lifetime becomes usable
     * and only cleared by the serialized close path (which the
     * drain makes unreachable while exchanges fly).
     * Streaming/COPY (#98 S2 attempt 3) pump through the same slot
     * IO threads via the shared ring protocol under stream_op_lock.
     * Unknown handles reject before any byte is sent. No in-process
     * fallback. */
    if (spawn_lifetime) {
        if (state != 1)
            return fail(out, PGINLINE_INVALID_STATE, "PostgreSQL engine is not usable");
        if (writer) {
            /* #98 S2 attempt 3: streaming and COPY ride the slot IO
             * thread through the shared ring protocol (one streaming
             * operation at a time under stream_op_lock). */
            struct request sreq = {.op = OP_EXCHANGE, .session_handle = session_handle,
                .input = input, .length = length,
                .request_id = request_id, .batch_guard = batch_guard, .writer = writer, .context = context,
                .reader = reader, .copy_mode = copy_mode, .types = types, .type_count = type_count,
                .ready = ready, .out = out};
            return submit_gated_stream(sreq);
        }
        return gated_exchange_engine(input, length, session_handle, out);
    }
    pginline_mutex_lock(&api_lock);
    int32_t rc;
    if (state != 1) rc = fail(out, PGINLINE_INVALID_STATE, "PostgreSQL engine is not usable");
    else if (spawn_lifetime) {
        /* Unreachable while the gated branch above stands; kept as
         * the serialized worker route for completeness. */
        if (writer || copy_mode)
            rc = fail(out, PGINLINE_INVALID_STATE,
                "Spawn-child gated lifetime: streaming/COPY transport is not available in the S4 foundation step; refusing to fall back to the default backend");
        else {
            struct request req = {.op = OP_EXCHANGE, .session_handle = session_handle,
                .input = input, .length = length,
                .request_id = request_id, .batch_guard = batch_guard, .writer = writer, .context = context,
                .reader = reader, .copy_mode = copy_mode, .types = types, .type_count = type_count,
                .ready = ready, .out = out};
            rc = submit(req);
            /* #88 S6-C1/C2: a gated failure is slot-scoped --
             * gated_exchange_engine already poisoned exactly that
             * slot (or, on postmaster exit, every slot). The engine
             * lifetime latch (state) therefore stays 1 so sibling
             * sessions remain usable; the managed layer faults only
             * the owning PgSession. Engine-scoped rejection still
             * happens above via state != 1. */
        }
    }
    else if (session_handle != PGINLINE_DEFAULT_SESSION)
        rc = fail(out, PGINLINE_INVALID_ARGUMENT, "Non-default session handles are not supported yet");
    else {
        struct request req = {.op = OP_EXCHANGE, .input = input, .length = length,
            .request_id = request_id, .batch_guard = batch_guard, .writer = writer, .context = context,
            .reader = reader, .copy_mode = copy_mode, .types = types, .type_count = type_count,
            .ready = ready, .out = out};
        rc = writer ? submit_stream(req) : submit(req);
        if (rc != PGINLINE_OK) state = 2;
    }
    pginline_mutex_unlock(&api_lock); return rc;
}
PGINLINE_API int32_t PGINLINE_CALL pginline_exchange(pginline_session_handle session_handle,
                                                     const uint8_t *input, size_t length, pginline_buffer *out)
{
    return exchange_request(session_handle, input, length, 0, false, NULL, NULL, NULL, 0, NULL, -1, NULL, out);
}

PGINLINE_API int32_t PGINLINE_CALL pginline_exchange_controlled(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t length, uint64_t request_id, pginline_buffer *out)
{
    return exchange_request(session_handle, input, length, request_id, false, NULL, NULL, NULL, 0, NULL, -1, NULL, out);
}

PGINLINE_API int32_t PGINLINE_CALL pginline_exchange_batch(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t length, uint64_t request_id, pginline_buffer *out)
{
    return exchange_request(session_handle, input, length, request_id, true, NULL, NULL, NULL, 0, NULL, -1, NULL, out);
}

PGINLINE_API int32_t PGINLINE_CALL pginline_exchange_stream(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t length, uint64_t request_id,
    pginline_write_callback writer, void *context, uint8_t *ready, pginline_buffer *out)
{
    if (!writer || !ready) {
        if (!out) return PGINLINE_INVALID_ARGUMENT;
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Streaming requires a callback and status output");
    }
    return exchange_request(session_handle, input, length, request_id, false, writer, context, NULL, 0, NULL, -1, ready, out);
}

PGINLINE_API int32_t PGINLINE_CALL pginline_copy(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t length, uint64_t request_id, int32_t direction,
    const uint32_t *types, int32_t type_count, pginline_read_callback reader,
    pginline_write_callback writer, void *context, uint8_t *ready, pginline_buffer *out)
{
    if (!out) return PGINLINE_INVALID_ARGUMENT;
    if (direction != 1 && direction != 2)
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Invalid COPY direction");
    return exchange_request(session_handle, input, length, request_id, false, writer, context,
                            reader, direction, types, type_count, ready, out);
}

PGINLINE_API int32_t PGINLINE_CALL pginline_close(pginline_session_handle session_handle, pginline_buffer *out)
{
    pgdiag_init_once();
    if (!out) return PGINLINE_INVALID_ARGUMENT;
    *out = (pginline_buffer){0};
    if (session_handle != PGINLINE_DEFAULT_SESSION && !spawn_prototype_enabled())
        return fail(out, PGINLINE_INVALID_ARGUMENT, "Non-default session handles are not supported yet");
    pginline_mutex_lock(&api_lock);
    int32_t rc = PGINLINE_OK;
    if (session_handle != PGINLINE_DEFAULT_SESSION) {
        /* Free exactly this handle's pooled connection; the lifetime
         * and every other session stay active. Unknown/released
         * handles reject before anything is closed. */
        if (state != 1)
            rc = fail(out, PGINLINE_INVALID_STATE, "PostgreSQL engine is not usable");
        else if (!spawn_lifetime)
            rc = fail(out, PGINLINE_INVALID_ARGUMENT, "Non-default session handles are not supported yet");
        else
            rc = submit((struct request){.op = OP_FREE_SESSION,
                                         .session_handle = session_handle,
                                         .out = out});
        pginline_mutex_unlock(&api_lock);
        return rc;
    }
    /* Only a proven-healthy OP_CLOSE (state was active, close_call ran the
     * terminate pump and the upstream reset, and bridge cleanup succeeded)
     * makes the process reusable. OP_STOP, failed startup and poisoned
     * exchanges keep the consumed/poisoned latch: fail closed. */
    bool reusable = false;
    if (worker_created) {
        bool closing = state == 1;
        pgdiag_log("CLOSE-API-SUBMIT-BEGIN", closing ? 1 : 0, (long)session_handle);
        if (closing) rc = submit((struct request){.op = OP_CLOSE, .out = out});
        else rc = submit((struct request){.op = OP_STOP, .out = out});
        pgdiag_log("CLOSE-API-SUBMIT-DONE", rc, 0);
        pgdiag_log("JOIN-WORKER-BEGIN", 0, 0);
        join_worker();
        pgdiag_log("JOIN-WORKER-DONE", 0, 0);
        reusable = closing && rc == PGINLINE_OK;
    }
    if (state != 0) state = reusable ? 0 : 2;
    pginline_mutex_unlock(&api_lock); return rc;
}
