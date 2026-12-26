/* Pure-C regression test for the gated spawn child environment seam
 * (native/src/spawn/spawn_child_env.h). The gated child postmaster must
 * receive LD_LIBRARY_PATH (provider dir prepended to the inherited host
 * value) and PGINLINE_DATA_DIR through a child-specific envp handed to
 * execve; the host process environment must never be mutated, not even
 * briefly, and each replaced key must appear exactly once.
 *
 * Build and run (no engine payload needed):
 *   gcc -std=c11 -Wall -Wextra -Werror -I native/src \
 *       tests/native/spawn_child_env_test.c -o /tmp/spawn_child_env_test
 *   /tmp/spawn_child_env_test
 */
#define _GNU_SOURCE
#include "spawn/spawn_child_env.h"

#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>

static void check(int ok, const char *message)
{
    if (!ok) { fprintf(stderr, "FAIL: %s\n", message); exit(1); }
}

static int count_key(char *const *envp, const char *key)
{
    size_t key_len = strlen(key);
    int count = 0;
    for (int i = 0; envp && envp[i]; ++i) {
        const char *entry = envp[i];
        const char *eq = strchr(entry, '=');
        size_t entry_key_len = eq ? (size_t)(eq - entry) : strlen(entry);
        if (entry_key_len == key_len && !strncmp(entry, key, key_len))
            count++;
    }
    return count;
}

static const char *value_of(char *const *envp, const char *key)
{
    size_t key_len = strlen(key);
    for (int i = 0; envp && envp[i]; ++i) {
        const char *entry = envp[i];
        const char *eq = strchr(entry, '=');
        size_t entry_key_len = eq ? (size_t)(eq - entry) : strlen(entry);
        if (entry_key_len == key_len && !strncmp(entry, key, key_len))
            return eq ? eq + 1 : NULL;
    }
    return NULL;
}

static size_t entry_count(char *const *envp)
{
    size_t count = 0;
    while (envp && envp[count]) count++;
    return count;
}

static void check_host_env_unchanged(const char *phase)
{
    const char *ld = getenv("LD_LIBRARY_PATH");
    const char *data = getenv("PGINLINE_DATA_DIR");
    if (!ld || strcmp(ld, "sentinel-host-lib")) {
        fprintf(stderr, "FAIL: host LD_LIBRARY_PATH mutated (%s): %s\n",
                phase, ld ? ld : "(unset)");
        exit(1);
    }
    if (!data || strcmp(data, "sentinel-host-data")) {
        fprintf(stderr, "FAIL: host PGINLINE_DATA_DIR mutated (%s): %s\n",
                phase, data ? data : "(unset)");
        exit(1);
    }
}

int main(void)
{
    /* The test process owns its environment; sentinels prove the seam
     * never writes through to the real host environment. */
    check(setenv("LD_LIBRARY_PATH", "sentinel-host-lib", 1) == 0, "setenv sentinel LD");
    check(setenv("PGINLINE_DATA_DIR", "sentinel-host-data", 1) == 0, "setenv sentinel DATA");

    spawn_child_env_free(NULL); /* must be a no-op */

    /* 1. Replace both keys exactly once, prepend provider dir to the
     * first inherited LD_LIBRARY_PATH, preserve everything else. */
    char *base[] = {
        "PATH=/usr/bin",
        "LD_LIBRARY_PATH=/host/lib",
        "PGINLINE_DATA_DIR=/old/data",
        "FOO=bar",
        "LD_LIBRARY_PATH=/dup/lib",
        "PGINLINE_DATA_DIR=/old2/data",
        "BAREKEY",
        NULL
    };
    char **envp = spawn_child_env_build(base, "/new/data", "/stage/lib");
    check(envp != NULL, "build returned NULL (case 1)");
    check(count_key(envp, "LD_LIBRARY_PATH") == 1, "LD_LIBRARY_PATH not exactly once (case 1)");
    check(count_key(envp, "PGINLINE_DATA_DIR") == 1, "PGINLINE_DATA_DIR not exactly once (case 1)");
    check(!strcmp(value_of(envp, "LD_LIBRARY_PATH"), "/stage/lib:/host/lib"),
          "LD_LIBRARY_PATH prepend wrong (case 1)");
    check(!strcmp(value_of(envp, "PGINLINE_DATA_DIR"), "/new/data"),
          "PGINLINE_DATA_DIR value wrong (case 1)");
    check(!strcmp(value_of(envp, "PATH"), "/usr/bin"), "PATH lost (case 1)");
    check(!strcmp(value_of(envp, "FOO"), "bar"), "FOO lost (case 1)");
    check(count_key(envp, "BAREKEY") == 1, "bare entry lost (case 1)");
    check(entry_count(envp) == 5, "entry count wrong (case 1)");
    /* The inherited strings themselves are untouched. */
    check(!strcmp(base[1], "LD_LIBRARY_PATH=/host/lib"), "base LD mutated");
    check(!strcmp(base[2], "PGINLINE_DATA_DIR=/old/data"), "base DATA mutated");
    check_host_env_unchanged("case1");
    spawn_child_env_free(envp);
    puts("PASS: spawn-child-env-replace-prepend-dedupe");

    /* 2. No provider dir (dladdr fallback): first inherited
     * LD_LIBRARY_PATH preserved verbatim, still exactly once. */
    envp = spawn_child_env_build(base, "/new/data", NULL);
    check(envp != NULL, "build returned NULL (case 2)");
    check(count_key(envp, "LD_LIBRARY_PATH") == 1, "LD not exactly once (case 2)");
    check(!strcmp(value_of(envp, "LD_LIBRARY_PATH"), "/host/lib"), "LD not preserved (case 2)");
    check(!strcmp(value_of(envp, "PGINLINE_DATA_DIR"), "/new/data"), "DATA wrong (case 2)");
    check_host_env_unchanged("case2");
    spawn_child_env_free(envp);
    puts("PASS: spawn-child-env-provider-null-preserves-host-ld");

    /* 3. No inherited LD_LIBRARY_PATH: provider alone, no colon. */
    char *base_no_ld[] = { "PATH=/usr/bin", NULL };
    envp = spawn_child_env_build(base_no_ld, "/new/data", "/stage/lib");
    check(envp != NULL, "build returned NULL (case 3)");
    check(!strcmp(value_of(envp, "LD_LIBRARY_PATH"), "/stage/lib"), "LD colon wrong (case 3)");
    check(entry_count(envp) == 3, "entry count wrong (case 3)");
    spawn_child_env_free(envp);

    /* 4. Empty inherited LD_LIBRARY_PATH: provider alone, no colon. */
    char *base_empty_ld[] = { "LD_LIBRARY_PATH=", NULL };
    envp = spawn_child_env_build(base_empty_ld, "/new/data", "/stage/lib");
    check(envp != NULL, "build returned NULL (case 4)");
    check(!strcmp(value_of(envp, "LD_LIBRARY_PATH"), "/stage/lib"), "LD empty-old wrong (case 4)");
    spawn_child_env_free(envp);
    puts("PASS: spawn-child-env-no-or-empty-host-ld");

    /* 5. Provider NULL and no inherited LD: no LD entry at all. */
    envp = spawn_child_env_build(base_no_ld, "/new/data", NULL);
    check(envp != NULL, "build returned NULL (case 5)");
    check(count_key(envp, "LD_LIBRARY_PATH") == 0, "unexpected LD entry (case 5)");
    check(count_key(envp, "PGINLINE_DATA_DIR") == 1, "DATA missing (case 5)");
    check(entry_count(envp) == 2, "entry count wrong (case 5)");
    spawn_child_env_free(envp);

    /* 6. NULL base environment behaves as empty. */
    envp = spawn_child_env_build(NULL, "/new/data", "/stage/lib");
    check(envp != NULL, "build returned NULL (case 6)");
    check(entry_count(envp) == 2, "entry count wrong (case 6)");
    spawn_child_env_free(envp);
    puts("PASS: spawn-child-env-empty-base");

    /* 7. NULL data_dir is rejected without touching anything. */
    check(spawn_child_env_build(base, NULL, "/stage/lib") == NULL, "NULL data_dir accepted");
    check_host_env_unchanged("case7");

    /* 8. End to end: fork + execve("/usr/bin/env") sees the replaced
     * child values, while the parent host environment stays intact. */
    char *base_exec[] = {
        "PATH=/usr/bin",
        "LD_LIBRARY_PATH=/host/lib",
        "PGINLINE_DATA_DIR=/old/data",
        NULL
    };
    char **child_env = spawn_child_env_build(base_exec, "/new/data", "/stage/lib");
    check(child_env != NULL, "build returned NULL (case 8)");
    int pipefd[2];
    check(pipe(pipefd) == 0, "pipe failed");
    pid_t pid = fork();
    check(pid >= 0, "fork failed");
    if (pid == 0) {
        /* Between fork and exec: async-signal-safe calls only. */
        if (dup2(pipefd[1], STDOUT_FILENO) < 0) _exit(126);
        close(pipefd[0]);
        close(pipefd[1]);
        char *const args[] = { "/usr/bin/env", NULL };
        execve("/usr/bin/env", args, child_env);
        _exit(127);
    }
    close(pipefd[1]);
    char output[4096];
    size_t used = 0;
    for (;;) {
        ssize_t n = read(pipefd[0], output + used, sizeof(output) - 1 - used);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) break;
        used += (size_t)n;
        if (used >= sizeof(output) - 1) break;
    }
    close(pipefd[0]);
    output[used] = '\0';
    int status = 0;
    check(waitpid(pid, &status, 0) == pid, "waitpid failed");
    check(WIFEXITED(status) && WEXITSTATUS(status) == 0, "env child did not exit cleanly");
    check(strstr(output, "LD_LIBRARY_PATH=/stage/lib:/host/lib\n") != NULL,
          "execve child LD_LIBRARY_PATH wrong");
    check(strstr(output, "PGINLINE_DATA_DIR=/new/data\n") != NULL,
          "execve child PGINLINE_DATA_DIR wrong");
    check(strstr(output, "PATH=/usr/bin\n") != NULL, "execve child PATH wrong");
    check(strstr(output, "/old/data") == NULL, "execve child kept stale PGINLINE_DATA_DIR");
    check_host_env_unchanged("case8");
    spawn_child_env_free(child_env);
    puts("PASS: spawn-child-env-execve-host-untouched");

    puts("PASS: spawn-child-env");
    return 0;
}
