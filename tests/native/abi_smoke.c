#define _GNU_SOURCE
#include "pginline.h"

#include <assert.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/time.h>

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
    int32_t rc = pginline_exchange(input, n + 5, &out);
    free(input); ok(rc, out);
    return out;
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
}

int main(int argc, char **argv)
{
    check(argc == 4, "usage: abi_smoke normal|fatal data-dir runtime-dir");
    check(pginline_abi_version() == PGINLINE_ABI_VERSION &&
          pginline_buffer_size() == sizeof(pginline_buffer), "ABI layout mismatch");
    pginline_free(NULL);
    struct sigaction action = {0};
    action.sa_handler = host_handler;
    sigemptyset(&action.sa_mask);
    check(sigaction(SIGUSR1, &action, NULL) == 0, "Host signal setup failed");
    struct itimerval timer = {{120, 0}, {120, 0}};
    check(setitimer(ITIMER_REAL, &timer, NULL) == 0, "Host timer setup failed");

    pginline_buffer out;
    int32_t rc = pginline_open(argv[2], argv[3], &out);
    ok(rc, out); pginline_free(out.data);
    check_host();

    if (strcmp(argv[1], "fatal") == 0) {
        /* Invalid but complete protocol frame: PostgreSQL FATAL 08P01.
         * Run exclusively against a disposable cluster in a separate host. */
        const uint8_t frame[] = {'?', 0, 0, 0, 4};
        rc = pginline_exchange(frame, sizeof(frame), &out);
        check(rc == PGINLINE_ENGINE_FAILED && out.data && out.length,
              "Fatal protocol error escaped or lacked diagnostic");
        fprintf(stdout, "FATAL diagnostic: %.*s\n", (int)out.length, (char *)out.data);
        pginline_free(out.data);
        rc = pginline_exchange(frame, sizeof(frame), &out);
        check(rc == PGINLINE_INVALID_STATE, "Poisoned engine accepted another request");
        pginline_free(out.data);
        rc = pginline_close(&out);
        ok(rc, out); pginline_free(out.data);
        check_host();
        puts("PASS: fatal-protocol-contained");
        return 0;
    }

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
    rc = pginline_exchange(invalid, sizeof(invalid), &out);
    check(rc == PGINLINE_INVALID_ARGUMENT && out.data, "Invalid-frame error missing");
    pginline_free(out.data);
    pginline_buffer recovered = query("SELECT 1");
    pginline_free(recovered.data);
    check_host();
    rc = pginline_close(&out);
    ok(rc, out); pginline_free(out.data);
    check_host();
    check(memcmp(snapshot, first.data, first.length) == 0, "Owned result changed after close");
    pginline_free(first.data); free(snapshot);
    puts("PASS: native-owned-buffers");
    puts("PASS: host-signal-timer-isolation");
    return 0;
}
