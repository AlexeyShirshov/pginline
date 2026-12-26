#ifndef PGINLINE_SPAWN_CHILD_ENV_H
#define PGINLINE_SPAWN_CHILD_ENV_H

#include <stdlib.h>
#include <string.h>

/* Child-specific environment for the gated spawn child postmaster
 * (Linux only; see spawn_child_start in postgres_bridge.c).
 *
 * The gated child receives two overrides without changing the host:
 *   LD_LIBRARY_PATH   provider library directory prepended to the
 *                     inherited host value, so a backend dlopen of a
 *                     consumer extension linked against the provider
 *                     (DT_NEEDED libpginline.so) resolves the SAME
 *                     stage's library; and
 *   PGINLINE_DATA_DIR the cluster data directory, the staged-identity
 *                     dfmgr guard marker in the child
 *                     (native/patches/0008).
 *
 * They used to be published with a real-environment setenv before
 * fork, which permanently polluted the host process environment (and
 * raced every other host thread reading it). Instead the envp for
 * execve is built here, parent-side before fork, from a caller-supplied
 * base environment (the real host environ at the spawn_child_start
 * call site). The host environment is never mutated, not even briefly.
 *
 * Semantics:
 *   - Every base entry except LD_LIBRARY_PATH / PGINLINE_DATA_DIR is
 *     preserved verbatim and in order (bare entries without '=' too).
 *   - All base entries for the two replaced keys are dropped, so each
 *     key appears exactly once in the result.
 *   - PGINLINE_DATA_DIR is always set to data_dir (required).
 *   - The LD_LIBRARY_PATH replacement is present exactly when a
 *     provider_dir is given or the base carried the key:
 *       provider given, host value non-empty: "<provider>:<host>"
 *       provider given, host value empty/absent: "<provider>"
 *       no provider: first host value preserved verbatim.
 *     An empty provider_dir is treated like NULL.
 *   - The base array and strings are read-only and must remain stable
 *     during the copy.
 *
 * Returns a malloc'd NULL-terminated array of malloc'd strings (free
 * with spawn_child_env_free), or NULL on invalid input (data_dir NULL)
 * or allocation failure, with any partial allocation already freed. */

static int spawn_child_env_key_is(const char *entry, const char *key)
{
    size_t key_len = strlen(key);
    const char *eq = strchr(entry, '=');
    size_t entry_key_len = eq ? (size_t)(eq - entry) : strlen(entry);
    return entry_key_len == key_len && !strncmp(entry, key, key_len);
}

static const char *spawn_child_env_first_value(char *const *base_env,
                                               const char *key)
{
    if (!base_env) return NULL;
    for (int i = 0; base_env[i]; ++i) {
        if (!spawn_child_env_key_is(base_env[i], key)) continue;
        const char *eq = strchr(base_env[i], '=');
        return eq ? eq + 1 : "";
    }
    return NULL;
}

static char *spawn_child_env_assignment(const char *key, const char *value)
{
    size_t key_len = strlen(key);
    size_t value_len = strlen(value);
    char *assignment = malloc(key_len + 1 + value_len + 1);
    if (!assignment) return NULL;
    memcpy(assignment, key, key_len);
    assignment[key_len] = '=';
    memcpy(assignment + key_len + 1, value, value_len + 1);
    return assignment;
}

static char **spawn_child_env_build(char *const *base_env,
                                    const char *data_dir,
                                    const char *provider_dir)
{
    static const char ld_key[] = "LD_LIBRARY_PATH";
    static const char data_key[] = "PGINLINE_DATA_DIR";
    if (!data_dir) return NULL;
    if (provider_dir && !*provider_dir) provider_dir = NULL;

    const char *host_ld = spawn_child_env_first_value(base_env, ld_key);
    int want_ld = provider_dir != NULL || host_ld != NULL;

    size_t kept = 0;
    if (base_env)
        for (int i = 0; base_env[i]; ++i)
            if (!spawn_child_env_key_is(base_env[i], ld_key) &&
                !spawn_child_env_key_is(base_env[i], data_key))
                kept++;

    size_t total = kept + 1 /* PGINLINE_DATA_DIR */ + (want_ld ? 1u : 0u);
    char **envp = calloc(total + 1, sizeof(*envp));
    if (!envp) return NULL;

    size_t out = 0;
    if (base_env) {
        for (int i = 0; base_env[i]; ++i) {
            if (spawn_child_env_key_is(base_env[i], ld_key) ||
                spawn_child_env_key_is(base_env[i], data_key))
                continue;
            envp[out] = strdup(base_env[i]);
            if (!envp[out]) goto fail;
            out++;
        }
    }
    if (want_ld) {
        char *assignment;
        if (provider_dir && host_ld && *host_ld) {
            size_t provider_len = strlen(provider_dir);
            size_t host_len = strlen(host_ld);
            size_t length = provider_len + 1 + host_len + 1;
            char *joined = malloc(length);
            if (!joined) goto fail;
            /* "provider:host" without delegating the join to setenv:
             * build the value, then wrap it as KEY=value. */
            memcpy(joined, provider_dir, provider_len);
            joined[provider_len] = ':';
            memcpy(joined + provider_len + 1, host_ld, host_len + 1);
            assignment = spawn_child_env_assignment(ld_key, joined);
            free(joined);
        } else if (provider_dir) {
            assignment = spawn_child_env_assignment(ld_key, provider_dir);
        } else {
            assignment = spawn_child_env_assignment(ld_key, host_ld);
        }
        if (!assignment) goto fail;
        envp[out++] = assignment;
    }
    envp[out] = spawn_child_env_assignment(data_key, data_dir);
    if (!envp[out]) goto fail;
    envp[out + 1] = NULL;
    return envp;

fail:
    for (size_t i = 0; i < out; ++i) free(envp[i]);
    free(envp);
    return NULL;
}

static void spawn_child_env_free(char **envp)
{
    if (!envp) return;
    for (int i = 0; envp[i]; ++i) free(envp[i]);
    free(envp);
}

#endif /* PGINLINE_SPAWN_CHILD_ENV_H */
