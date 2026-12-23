#define _GNU_SOURCE
#include "pginline.h"

#include <assert.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#include <signal.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/time.h>
#include <time.h>
#ifdef __APPLE__
#include <libproc.h>
#include <limits.h>
#include <locale.h>
static char caller_cwd[PATH_MAX];
#endif

static void check(int ok, const char *message)
{
    if (!ok) { fprintf(stderr, "%s\n", message); exit(1); }
}
static void ok(int32_t status, pginline_buffer out)
{
    if (status) {
        fprintf(stderr, "Native status %d: %.*s\n", status, (int)out.length, out.data ? (char *)out.data : "");
        pginline_free(out.data); exit(1);
    }
}
static pginline_buffer query(const char *sql)
{
    size_t n = strlen(sql) + 1;
    uint8_t *input = malloc(n + 5);
    check(input != NULL, "malloc failed");
    uint32_t length = (uint32_t)(n + 4);
    input[0] = 'Q'; input[1] = length >> 24; input[2] = length >> 16;
    input[3] = length >> 8; input[4] = length;
    memcpy(input + 5, sql, n);
    pginline_buffer out;
    int32_t rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, input, n + 5, &out);
    free(input); ok(rc, out);
    return out;
}
/* Inspect frames, not a byte substring: ErrorResponse must precede one
 * terminal ReadyForQuery, and no skipped command may run after Parse fails. */
static void check_parse_error(pginline_buffer out)
{
    size_t pos = 0;
    int errors = 0, ready = 0;
    while (pos < out.length) {
        check(out.length - pos >= 5, "Truncated error response frame");
        const uint8_t *p = out.data + pos;
        uint32_t n = ((uint32_t)p[1] << 24) | ((uint32_t)p[2] << 16) |
                     ((uint32_t)p[3] << 8) | p[4];
        check(n >= 4 && n <= out.length - pos - 1, "Invalid error response length");
        check(!ready, "Response continued after ReadyForQuery");
        if (p[0] == 'E') {
            check(memmem(p + 5, n - 4, "C42601", 7) != NULL, "Parse error lacked SQLSTATE 42601");
            errors++;
        } else if (p[0] == 'Z') {
            check(n == 5 && p[5] == 'I', "Incorrect ReadyForQuery transaction state");
            ready++;
        } else {
            check(p[0] != '1' && p[0] != '2' && p[0] != 'T' && p[0] != 'D' &&
                  p[0] != 'C', "Failed Parse unexpectedly executed a skipped message");
        }
        pos += 1 + n;
    }
    check(errors == 1 && ready == 1, "Expected exactly one ErrorResponse and terminal ReadyForQuery");
}

struct stream_probe {
    pthread_t caller;
    size_t bytes;
};
static int32_t count_stream(void *context, const uint8_t *bytes, size_t count)
{
    struct stream_probe *probe = context;
    check(pthread_equal(probe->caller, pthread_self()), "Callback ran on the private PostgreSQL worker");
    check(bytes != NULL && count > 0 && count <= 64u * 1024u, "Invalid native streaming chunk");
    probe->bytes += count;
    return 0;
}

static void *cancel_after_delay(void *context)
{
    uint64_t id = *(const uint64_t *)context;
    struct timespec delay = {0, 150000000};
    while (nanosleep(&delay, &delay) != 0 && errno == EINTR) {}
    pginline_cancel(PGINLINE_DEFAULT_SESSION, id);
    return NULL;
}

struct copy_probe {
    pthread_t caller;
    const char *input;
    size_t input_offset;
    uint8_t output[4096];
    size_t output_size;
};
static int32_t copy_input(void *context, uint8_t *buffer, size_t capacity)
{
    struct copy_probe *probe = context;
    check(pthread_equal(probe->caller, pthread_self()), "COPY input callback ran on native worker");
    size_t remaining = strlen(probe->input) - probe->input_offset;
    if (remaining > capacity) remaining = capacity;
    memcpy(buffer, probe->input + probe->input_offset, remaining);
    probe->input_offset += remaining;
    return (int32_t)remaining;
}
static int32_t copy_output(void *context, const uint8_t *bytes, size_t length)
{
    struct copy_probe *probe = context;
    check(pthread_equal(probe->caller, pthread_self()), "COPY output callback ran on native worker");
    check(length <= sizeof(probe->output) - probe->output_size, "Test COPY response too large");
    memcpy(probe->output + probe->output_size, bytes, length);
    probe->output_size += length;
    return 0;
}
static void run_copy_probe(void)
{
    pginline_buffer result = query("CREATE TEMP TABLE c_copy_probe(id int)");
    pginline_free(result.data);
    struct copy_probe probe = {.caller = pthread_self(), .input = "1\n2\n"};
    const char *commands[] = {"COPY c_copy_probe FROM STDIN", "COPY (SELECT id FROM c_copy_probe ORDER BY id) TO STDOUT"};
    for (int i = 0; i < 2; i++) {
        const char *sql = commands[i];
        size_t n = strlen(sql) + 1;
        uint8_t packet[256];
        uint32_t len = (uint32_t)(n + 4);
        check(n + 5 <= sizeof(packet), "Test COPY request too long");
        packet[0] = 'Q'; packet[1] = len >> 24; packet[2] = len >> 16;
        packet[3] = len >> 8; packet[4] = len;
        memcpy(packet + 5, sql, n);
        pginline_buffer out;
        uint8_t ready = 0;
        probe.output_size = 0;
        int32_t rc = pginline_copy(PGINLINE_DEFAULT_SESSION, packet, n + 5, 0, i + 1, NULL, -1,
            i == 0 ? copy_input : NULL, copy_output, &probe, &ready, &out);
        ok(rc, out);
        check(!out.data && ready == 'I' && memmem(probe.output, probe.output_size, "COPY 2", 7),
              "Native COPY completion failed");
        if (i == 0) check(probe.input_offset == 4, "Native COPY did not consume input");
        else {
            const uint8_t rows[] = {'d',0,0,0,6,'1','\n','d',0,0,0,6,'2','\n'};
            check(memmem(probe.output, probe.output_size, rows, sizeof(rows)) != NULL, "Native COPY output mismatch");
        }
    }
    puts("PASS: native-copy-transport");
}

static void host_handler(int signo) { (void)signo; }
static void check_host(void)
{
    struct sigaction action;
    struct itimerval timer;
    check(sigaction(SIGUSR1, NULL, &action) == 0 && action.sa_handler == host_handler,
          "Host signal handler was replaced");
    check(getitimer(ITIMER_REAL, &timer) == 0 && timer.it_value.tv_sec > 0 &&
          timer.it_interval.tv_sec == 120, "Host interval timer was changed");
#ifdef __APPLE__
    char actual[PATH_MAX];
    check(getcwd(actual, sizeof(actual)) && !strcmp(actual, caller_cwd), "Host cwd changed");
    const char *user = getenv("PGUSER");
    check(user && !strcmp(user, "abi-host-user"), "Host environment changed");
    check(optind == 17 && opterr == 0, "Host getopt state changed");
#endif
}

/* A pure C host separates native descriptor ownership from lazy CLR files,
 * pipes and threadpool allocations. No probe-created fd is counted. */
struct fd_item {
    int fd, flags;
    dev_t dev;
    ino_t ino;
};
struct fd_inventory {
    struct fd_item item[256];
    size_t count;
};

static struct fd_inventory snapshot(const char *phase)
{
    struct fd_inventory result = {0};
#ifdef __APPLE__
    /* Darwin shares the process descriptor table. Snapshot actual host
     * entries with libproc; allow additional worker-owned entries only
     * while active, require exact restoration after the worker joins. */
    struct proc_fdinfo descriptors[1024];
    int bytes = proc_pidinfo(getpid(), PROC_PIDLISTFDS, 0, descriptors, sizeof(descriptors));
    check(bytes > 0 && (size_t)bytes < sizeof(descriptors) &&
          bytes % (int)sizeof(descriptors[0]) == 0, "Cannot enumerate Darwin descriptors");
    for (size_t i = 0; i < (size_t)bytes / sizeof(descriptors[0]); ++i) {
        int fd = descriptors[i].proc_fd;
        struct stat st = {0};
        int flags = fcntl(fd, F_GETFD);
        /* Include kqueue and other valid descriptors without stat metadata.
         * No engine thread is changing this table between ABI requests. */
        check(flags >= 0, "Cannot inspect Darwin descriptor flags");
        (void)fstat(fd, &st);
        check(result.count < sizeof(result.item)/sizeof(result.item[0]), "Unexpected host fd inventory size");
        result.item[result.count++] = (struct fd_item){fd, flags, st.st_dev, st.st_ino};
        printf("NATIVE-FD %s %d type=%u dev=%llu ino=%llu flags=%d\n",
               phase, fd, (unsigned)descriptors[i].proc_fdtype,
               (unsigned long long)st.st_dev, (unsigned long long)st.st_ino, flags);
    }
#else
    DIR *dir = opendir("/proc/self/fd");
    check(dir != NULL, "Cannot enumerate host descriptors");
    int own = dirfd(dir);
    struct dirent *entry;
    while ((entry = readdir(dir)) != NULL) {
        char *end;
        long fd = strtol(entry->d_name, &end, 10);
        if (!*entry->d_name || *end || fd < 0 || fd > 2147483647L || fd == own)
            continue;
        struct stat st;
        if (fstat((int)fd, &st) != 0) continue;
        check(result.count < sizeof(result.item) / sizeof(result.item[0]), "Unexpected host fd inventory size");
        int flags = fcntl((int)fd, F_GETFD);
        char name[64], target[512];
        snprintf(name, sizeof(name), "/proc/self/fd/%ld", fd);
        ssize_t n = readlink(name, target, sizeof(target) - 1);
        if (n < 0) continue;
        target[n] = '\0';
        result.item[result.count++] = (struct fd_item){(int)fd, flags, st.st_dev, st.st_ino};
        printf("NATIVE-FD %s %ld dev=%llu ino=%llu flags=%d %s\n", phase, fd,
               (unsigned long long)st.st_dev, (unsigned long long)st.st_ino, flags, target);
    }
    closedir(dir);
#endif
    return result;
}

static void same_descriptors(const struct fd_inventory *before, const char *phase)
{
    struct fd_inventory actual = snapshot(phase);
#ifdef __APPLE__
    if (strcmp(phase, "active") && strcmp(phase, "after-query"))
#endif
    {
        if (actual.count != before->count) {
            fprintf(stderr, "Descriptor inventory %s: expected %zu, actual %zu\n",
                    phase, before->count, actual.count);
            fflush(stdout);
        }
        check(actual.count == before->count, "Native engine leaked a descriptor into the host table");
    }
    for (size_t i = 0; i < before->count; i++) {
        const struct fd_item *expected = &before->item[i];
        int found = 0;
        for (size_t j = 0; j < actual.count; j++) {
            const struct fd_item *item = &actual.item[j];
            if (item->fd == expected->fd && item->dev == expected->dev &&
                item->ino == expected->ino && item->flags == expected->flags)
                found = 1;
        }
        check(found, "Native engine closed or replaced a host-owned descriptor");
    }
}

static void verify_private_worker(int sentinel)
{
#ifdef __APPLE__
    /* Shared Darwin fd table: the previous archive probe proves denied
     * foreign I/O. The common ABI test checks host pipe survival and
     * exact descriptor restoration after joining its private worker. */
    struct stat expected;
    check(fstat(sentinel, &expected) == 0, "Host pipe unavailable");
#else
    struct stat expected;
    check(fstat(sentinel, &expected) == 0, "Host pipe unavailable");
    DIR *tasks = opendir("/proc/self/task");
    check(tasks != NULL, "Cannot enumerate worker thread");
    int workers = 0;
    struct dirent *task;
    while ((task = readdir(tasks)) != NULL) {
        char *end;
        long tid = strtol(task->d_name, &end, 10);
        if (!*task->d_name || *end || tid <= 0 || tid == getpid()) continue;
        char path[96];
        snprintf(path, sizeof(path), "/proc/self/task/%ld/fd", tid);
        DIR *fds = opendir(path);
        check(fds != NULL, "Cannot inspect worker fd table");
        struct dirent *fd;
        int seen = 0;
        while ((fd = readdir(fds)) != NULL) {
            char *fd_end;
            long number = strtol(fd->d_name, &fd_end, 10);
            if (!*fd->d_name || *fd_end || number < 0) continue;
            char link[128], target[512];
            snprintf(link, sizeof(link), "%s/%ld", path, number);
            struct stat st;
            if (stat(link, &st) != 0) continue;
            check(st.st_dev != expected.st_dev || st.st_ino != expected.st_ino,
                  "Worker retained an unrelated host pipe");
            ssize_t n = readlink(link, target, sizeof(target) - 1);
            if (n >= 0) {
                target[n] = '\0';
                printf("WORKER-FD active tid=%ld fd=%ld %s\n", tid, number, target);
            }
            if (number >= 3) seen++;
        }
        closedir(fds);
        check(seen > 0, "Worker did not expose its private native descriptors");
        workers++;
    }
    closedir(tasks);
    check(workers == 1, "Expected exactly one native worker thread");
#endif
}

int main(int argc, char **argv)
{
    check(argc == 4, "usage: abi_smoke normal|fatal|startup data-dir runtime-dir");
    check(pginline_abi_version() == PGINLINE_ABI_VERSION &&
          pginline_buffer_size() == sizeof(pginline_buffer), "ABI layout mismatch");
    pginline_free(NULL);
#ifdef __APPLE__
    check(getcwd(caller_cwd, sizeof(caller_cwd)) != NULL, "Cannot capture host cwd");
    check(setenv("PGUSER", "abi-host-user", 1) == 0, "Cannot seed host environment");
    optind = 17; opterr = 0;
#endif
    struct sigaction action = {0};
    action.sa_handler = host_handler;
    sigemptyset(&action.sa_mask);
    check(sigaction(SIGUSR1, &action, NULL) == 0, "Host signal setup failed");
    struct itimerval timer = {{120, 0}, {120, 0}};
    check(setitimer(ITIMER_REAL, &timer, NULL) == 0, "Host timer setup failed");

    int sentinel[2];
    check(pipe(sentinel) == 0, "Cannot create host-owned sentinel pipe");
    struct fd_inventory before = snapshot("before");
    pginline_buffer out;
    int32_t rc = pginline_open(PGINLINE_DEFAULT_SESSION, argv[2], argv[3], &out);
    if (strcmp(argv[1], "startup") == 0) {
        check(rc == PGINLINE_STARTUP_FAILED && out.data && out.length, "Expected contained startup failure");
        pginline_free(out.data);
        same_descriptors(&before, "startup-failed");
        check_host();
        close(sentinel[0]); close(sentinel[1]);
        puts("PASS: native-startup-fd-isolation");
        return 0;
    }
    ok(rc, out); pginline_free(out.data);
    check_host();
    same_descriptors(&before, "active");
    verify_private_worker(sentinel[0]);
#ifdef __APPLE__
    char pid[32];
    snprintf(pid, sizeof(pid), "%ld", (long)getpid());
    pginline_buffer identity = query("SELECT pg_backend_pid()::text");
    size_t pid_length = strlen(pid);
    uint8_t pid_row[64] = {'D',0,0,0,0,0,1,0,0,0,0};
    check(pid_length <= sizeof(pid_row)-11, "Unexpected host PID length");
    pid_row[4] = (uint8_t)(10+pid_length);
    pid_row[10] = (uint8_t)pid_length;
    memcpy(pid_row+11, pid, pid_length);
    check(memmem(identity.data, identity.length, pid_row, 11+pid_length) != NULL,
          "PostgreSQL backend is not in the caller process");
    pginline_free(identity.data);
    /* The archive smoke creates the extension in the copied fixture.
     * Exercise its code through the public shared-library ABI as well;
     * exact descriptor restoration is still required after close. */
    if (!strcmp(argv[1], "normal") || !strcmp(argv[1], "reopen")) {
        pginline_buffer distance = query("SELECT ('[1,2,3]'::vector <-> '[1,2,4]'::vector)::text");
        const uint8_t vector_row[] = {'D',0,0,0,11,0,1,0,0,0,1,'1'};
        check(memmem(distance.data, distance.length, vector_row, sizeof(vector_row)) != NULL,
              "Static vector distance through the shared ABI failed");
        pginline_free(distance.data);
        puts("PASS: macos-abi-static-pgvector");
    }
    if (!strcmp(argv[1], "reopen")) {
        pginline_buffer persisted = query("SELECT v::text FROM macos_abi_probe");
        const uint8_t expected[] = {'D',0,0,0,12,0,1,0,0,0,2,'4','2'};
        check(memmem(persisted.data, persisted.length, expected, sizeof(expected)) != NULL,
              "ABI cluster persistence failed");
        pginline_free(persisted.data);
        rc = pginline_close(PGINLINE_DEFAULT_SESSION, &out);
        ok(rc, out); pginline_free(out.data);
        check_host();
        same_descriptors(&before, "reopen-closed");
        close(sentinel[0]); close(sentinel[1]);
        puts("PASS: macos-abi-reopen");
        return 0;
    }
#endif

    if (strcmp(argv[1], "fatal") == 0) {
        /* Invalid but complete protocol frame: PostgreSQL FATAL 08P01.
         * Run exclusively against a disposable cluster in a separate host. */
        const uint8_t frame[] = {'?', 0, 0, 0, 4};
        rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, frame, sizeof(frame), &out);
        check(rc == PGINLINE_ENGINE_FAILED && out.data && out.length,
              "Fatal protocol error escaped or lacked diagnostic");
        fprintf(stdout, "FATAL diagnostic: %.*s\n", (int)out.length, (char *)out.data);
        pginline_free(out.data);
        rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, frame, sizeof(frame), &out);
        check(rc == PGINLINE_INVALID_STATE, "Poisoned engine accepted another request");
        pginline_free(out.data);
        rc = pginline_close(PGINLINE_DEFAULT_SESSION, &out);
        ok(rc, out); pginline_free(out.data);
        check_host();
        same_descriptors(&before, "fatal-closed");
        close(sentinel[0]); close(sentinel[1]);
        puts("PASS: native-fatal-fd-isolation");
        puts("PASS: fatal-protocol-contained");
        return 0;
    }

#ifdef __APPLE__
    pginline_buffer setup = query("CREATE TABLE macos_abi_probe(v int); INSERT INTO macos_abi_probe VALUES (42)");
    check(!memmem(setup.data, setup.length, "C42601", 6) &&
          memmem(setup.data, setup.length, "INSERT 0 1", 10), "ABI persistent setup failed");
    pginline_free(setup.data);
    setup = query("DO $$ BEGIN IF (SELECT v FROM macos_abi_probe) <> 42 THEN RAISE EXCEPTION 'static plpgsql'; END IF; END $$");
    const uint8_t do_done[] = {'C',0,0,0,7,'D','O',0};
    check(memmem(setup.data, setup.length, do_done, sizeof(do_done)) != NULL,
          "Static PL/pgSQL through ABI failed");
    pginline_free(setup.data);
    setup = query("SET statement_timeout = '150ms'");
    pginline_free(setup.data);
    setup = query("SELECT pg_sleep(3)");
    check(memmem(setup.data, setup.length, "C57014", 6) &&
          memmem(setup.data, setup.length, "canceling statement due to statement timeout",
                 sizeof("canceling statement due to statement timeout") - 1),
          "Uncontrolled ABI exchange lost private timer");
    pginline_free(setup.data);
    setup = query("SET statement_timeout = 0"); pginline_free(setup.data);
    puts("PASS: macos-abi-private-timeout-and-plpgsql");
#endif
    pginline_buffer first = query("SELECT 12345");
    check(first.data && first.length, "Empty owned result");
    uint8_t *snapshot = malloc(first.length);
    check(snapshot != NULL, "malloc failed");
    memcpy(snapshot, first.data, first.length);
    for (int i = 0; i < 20; i++) {
        pginline_buffer next = query("SELECT 67890");
        check(next.data && next.data != first.data, "Result ownership was reused");
        pginline_free(next.data);
    }
    const uint8_t invalid[] = {'Q', 0, 0, 0, 4};
    rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, invalid, sizeof(invalid), &out);
    check(rc == PGINLINE_INVALID_ARGUMENT && out.data, "Invalid-frame error missing");
    pginline_free(out.data);
    const uint8_t extended[] = {
        80, 0, 0, 0, 26, 0, 83, 69, 76, 69, 67, 84, 32, 36, 49, 58, 58, 105, 110, 116, 0, 0, 1, 0, 0, 0, 23,
        66, 0, 0, 0, 22, 0, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 4, 0, 0, 0, 42, 0, 0,
        68, 0, 0, 0, 6, 80, 0,
        69, 0, 0, 0, 9, 0, 0, 0, 0, 0,
        83, 0, 0, 0, 4
    };
    rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, extended, sizeof(extended) - 5, &out);
    check(rc == PGINLINE_INVALID_ARGUMENT && out.data, "Missing Sync was accepted");
    pginline_free(out.data);
    uint8_t malformed[sizeof(extended)];
    memcpy(malformed, extended, sizeof(extended));
    malformed[28] = 0xff; /* impossible Bind frame length */
    rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, malformed, sizeof(malformed), &out);
    check(rc == PGINLINE_INVALID_ARGUMENT && out.data, "Malformed Bind frame was accepted");
    pginline_free(out.data);
    /* Same valid frame sequence, intentionally invalid SQL in Parse. This
     * reproduces the upstream premature ReadyForQuery ordering bug. */
    memcpy(malformed, extended, sizeof(extended));
    malformed[6] = 'X'; /* XELECT $1::int */
    rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, malformed, sizeof(malformed), &out);
    ok(rc, out);
    check_parse_error(out);
    pginline_free(out.data);
    /* The next complete extended request must work without reconnecting. */
    rc = pginline_exchange(PGINLINE_DEFAULT_SESSION, extended, sizeof(extended), &out);
    ok(rc, out);
    const uint8_t row[] = {'D',0,0,0,12,0,1,0,0,0,2,'4','2'};
    check(out.data && memmem(out.data, out.length, row, sizeof(row)), "Native binary Bind did not return 42");
    pginline_free(out.data);
    puts("PASS: extended-frame-validation");
    const char large_sql[] = "SELECT repeat('x', 17 * 1024 * 1024)";
    uint8_t stream_input[sizeof(large_sql) + 5];
    uint32_t stream_len = sizeof(large_sql) + 4;
    stream_input[0] = 'Q'; stream_input[1] = stream_len >> 24; stream_input[2] = stream_len >> 16;
    stream_input[3] = stream_len >> 8; stream_input[4] = stream_len;
    memcpy(stream_input + 5, large_sql, sizeof(large_sql));
    struct stream_probe stream = {.caller = pthread_self()};
    uint8_t ready = 0;
    rc = pginline_exchange_stream(PGINLINE_DEFAULT_SESSION, stream_input, sizeof(stream_input), 0, count_stream, &stream, &ready, &out);
    ok(rc, out);
    check(stream.bytes > 16u * 1024u * 1024u && ready == 'I' && !out.data && !out.length,
          "Native stream was truncated or buffered");
    puts("PASS: native-stream-transport");
    const char slow_sql[] = "SELECT pg_sleep(10)";
    uint8_t slow_input[sizeof(slow_sql) + 5];
    uint32_t slow_len = sizeof(slow_sql) + 4;
    slow_input[0] = 'Q'; slow_input[1] = slow_len >> 24; slow_input[2] = slow_len >> 16;
    slow_input[3] = slow_len >> 8; slow_input[4] = slow_len;
    memcpy(slow_input + 5, slow_sql, sizeof(slow_sql));
    uint64_t request_id = 42;
    pthread_t canceller;
    check(pthread_create(&canceller, NULL, cancel_after_delay, &request_id) == 0, "Cannot create cancellation caller");
    rc = pginline_exchange_controlled(PGINLINE_DEFAULT_SESSION, slow_input, sizeof(slow_input), request_id, &out);
    check(pthread_join(canceller, NULL) == 0, "Cannot join cancellation caller");
    ok(rc, out);
    check(out.data && memmem(out.data, out.length, "C57014", 7), "Native cancellation did not return SQLSTATE 57014");
    pginline_free(out.data);
    /* A late cancel of request 42 must not affect 43. */
    pginline_cancel(PGINLINE_DEFAULT_SESSION, request_id);
    rc = pginline_exchange_controlled(PGINLINE_DEFAULT_SESSION, extended, sizeof(extended), request_id + 1, &out);
    ok(rc, out);
    check(out.data && memmem(out.data, out.length, row, sizeof(row)), "Late cancellation affected the next request");
    pginline_free(out.data);
    check_host();
    puts("PASS: native-request-cancellation");
    run_copy_probe();
    pginline_buffer recovered = query("SELECT 1");
    pginline_free(recovered.data);
    check_host();
    same_descriptors(&before, "after-query");
    rc = pginline_close(PGINLINE_DEFAULT_SESSION, &out);
    ok(rc, out); pginline_free(out.data);
    check_host();
    same_descriptors(&before, "closed");
    close(sentinel[0]); close(sentinel[1]);
    puts("PASS: native-fd-isolation");
    check(memcmp(snapshot, first.data, first.length) == 0, "Owned result changed after close");
    pginline_free(first.data); free(snapshot);
    puts("PASS: native-owned-buffers");
    puts("PASS: host-signal-timer-isolation");
    return 0;
}
