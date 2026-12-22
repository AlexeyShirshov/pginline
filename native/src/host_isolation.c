#define _GNU_SOURCE
#include "host_isolation.h"
#include <dlfcn.h>
#include <errno.h>
#include <locale.h>
#include <limits.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <unistd.h>

/* GNU linker wraps references from the static engine archive only, not host
 * or libc calls. Shared-library extensions are accepted only under the
 * staged-identity rule at the dlopen wrap below (step A, Linux).
 * All engine calls execute on one worker. */
struct entry { char *name, *value; struct entry *next; };
static struct entry *environment;
static struct sigaction actions[NSIG];
static locale_t worker_locale;

/* Private getopt state; PostgreSQL portability sources are renamed at build. */
int __wrap_optind = 1, __wrap_opterr = 1, __wrap_optopt;
char *__wrap_optarg;

char *__wrap_getenv(const char *name)
{
    if (!name) return NULL;
    for (struct entry *e = environment; e; e = e->next)
        if (!strcmp(e->name, name)) return e->value;
    return NULL;
}

int __wrap_setenv(const char *name, const char *value, int overwrite)
{
    if (!name || !*name || strchr(name, '=') || !value) {
        errno = EINVAL; return -1;
    }
    for (struct entry *e = environment; e; e = e->next) {
        if (strcmp(e->name, name)) continue;
        if (!overwrite) return 0;
        char *copy = strdup(value);
        if (!copy) return -1;
        free(e->value); e->value = copy; return 0;
    }
    struct entry *e = calloc(1, sizeof(*e));
    if (!e) return -1;
    e->name = strdup(name); e->value = strdup(value);
    if (!e->name || !e->value) {
        free(e->name); free(e->value); free(e); return -1;
    }
    e->next = environment; environment = e; return 0;
}

int pginline_env_set(const char *name, const char *value)
{
    return __wrap_setenv(name, value, 1);
}

int __wrap_unsetenv(const char *name)
{
    if (!name || !*name || strchr(name, '=')) { errno = EINVAL; return -1; }
    struct entry **link = &environment;
    while (*link) {
        struct entry *e = *link;
        if (!strcmp(e->name, name)) {
            *link = e->next;
            free(e->name); free(e->value); free(e); break;
        }
        link = &e->next;
    }
    return 0;
}

int __wrap_putenv(char *assignment)
{
    const char *separator = strchr(assignment, '=');
    if (!separator) return __wrap_unsetenv(assignment);
    char *name = strndup(assignment, (size_t)(separator - assignment));
    if (!name) return -1;
    int rc = __wrap_setenv(name, separator + 1, 1);
    free(name); return rc;
}

/* Linux milestone supports C/POSIX libc locale only. Never change the global
 * locale or claim a different locale is supported. */
char *__wrap_setlocale(int category, const char *locale)
{
    static char c_locale[] = "C";
    (void)category;
    return !locale || !*locale || !strcmp(locale, "C") ||
           !strcmp(locale, "POSIX") ? c_locale : NULL;
}

char **__wrap_save_ps_display_args(int argc, char **argv)
{
    (void)argc;
    /* PostgreSQL's normal implementation can relocate the host environ. */
    return argv;
}

int __wrap_sigaction(int signo, const struct sigaction *action, struct sigaction *old)
{
    if (signo <= 0 || signo >= NSIG || signo == SIGKILL || signo == SIGSTOP) {
        errno = EINVAL; return -1;
    }
    if (old) *old = actions[signo];
    if (action) actions[signo] = *action;
    return 0;
}

typedef void (*signal_handler)(int);
signal_handler __wrap_signal(int signo, signal_handler handler)
{
    struct sigaction act = {0}, old = {0};
    act.sa_handler = handler; sigemptyset(&act.sa_mask);
    if (__wrap_sigaction(signo, &act, &old)) return SIG_ERR;
    return old.sa_handler;
}

int __real_kill(pid_t pid, int signo);
int __wrap_kill(pid_t pid, int signo)
{
    if (signo == 0) return __real_kill(pid, 0); /* liveness only */
    /* Only worker-local latch wakeup is meaningful. SIGURG is blocked and
     * consumed through signalfd on this Linux engine. */
    if (pid == getpid() && signo == SIGURG) {
        int rc = pthread_kill(pthread_self(), signo);
        if (rc) { errno = rc; return -1; }
        return 0;
    }
    errno = EPERM; return -1;
}

int __wrap_setitimer(int which, const struct itimerval *value, struct itimerval *old)
{
    (void)which; (void)value;
    /* Upstream native query timers already do not operate; also cover
     * pglitec's separately compiled clear_setitimer at shutdown. */
    if (old) memset(old, 0, sizeof(*old));
    return 0;
}

FILE *__real_freopen(const char *path, const char *mode, FILE *stream);
FILE *__wrap_freopen(const char *path, const char *mode, FILE *stream)
{
    if (stream == stdin || stream == stdout || stream == stderr) { errno = EPERM; return NULL; }
    return __real_freopen(path, mode, stream);
}
int __real_fflush(FILE *stream);
int __wrap_fflush(FILE *stream) { return stream ? __real_fflush(stream) : 0; }

/* PostgreSQL normally loads extension DSOs with RTLD_GLOBAL. In a shared
 * .NET host that can also promote the engine's dependencies globally.
 * The reviewed PL/pgSQL module explicitly depends on libpginline.so;
 * inter-extension global symbol lookup is outside the embedded contract.
 *
 * Step A (Linux) staged-only native acceptance: the bridge records the
 * cluster data directory and resolved runtime directory at engine open.
 * A dlopen from the static engine archive is allowed only when the
 * canonical file lies directly inside <runtime>/lib/postgresql and is
 * either a reviewed bundled module (plpgsql.so / vector.so, the previous
 * path) or a library the managed consumer-extension staging placed for
 * this data directory, i.e. `lib/postgresql/<name>` is present in the
 * tracking record .pginline-consumer-extensions.json (the file name must
 * match ConsumerExtensionStaging.TrackingFileName on the managed side).
 * Managed staging hash-verifies the bytes before and after placement;
 * native checks canonical path + tracking membership. A same-user writer
 * who can replace a staged file can equally rewrite the tracking record
 * and cluster config in the same directories, so the hash is not
 * re-verified here; loaded code is never sandboxed. Anything else —
 * a manually placed pkglib file, an unstaged absolute path, a $libdir
 * load with no staging for this data directory — is rejected with EPERM
 * before the real dlopen. */
static char *staged_data_dir;
static char *staged_runtime_dir;

int pginline_set_staged_extension_roots(const char *data_dir, const char *runtime_dir)
{
    if (!data_dir || !runtime_dir) { errno = EINVAL; return errno; }
    char *data_copy = strdup(data_dir);
    char *runtime_copy = strdup(runtime_dir);
    if (!data_copy || !runtime_copy) {
        int failure = errno ? errno : ENOMEM;
        free(data_copy); free(runtime_copy);
        return failure;
    }
    free(staged_data_dir); free(staged_runtime_dir);
    staged_data_dir = data_copy; staged_runtime_dir = runtime_copy;
    return 0;
}

static void clear_staged_extension_roots(void)
{
    free(staged_data_dir); staged_data_dir = NULL;
    free(staged_runtime_dir); staged_runtime_dir = NULL;
}

static char *canonical_candidate(const char *path)
{
    char *canonical = realpath(path, NULL);
    if (canonical) return canonical;
    /* PostgreSQL appends the loadable suffix in dfmgr before dlopen; retry
     * the suffixed name defensively. A missing file still fails closed,
     * and identity is judged on the resolved file either way. */
    size_t length = strlen(path) + strlen(".so") + 1;
    char *suffixed = malloc(length);
    if (!suffixed) return NULL;
    snprintf(suffixed, length, "%s.so", path);
    canonical = realpath(suffixed, NULL);
    free(suffixed);
    return canonical;
}

/* Targeted scan of the managed tracking record (fixed schema-1 shape,
 * written atomically; paths are validated plain relative paths with no
 * escapes). Missing, oversized or malformed records fail closed. */
static int tracking_lists(const char *relative)
{
    if (!staged_data_dir || !relative) return 0;
    static const char name[] = "/.pginline-consumer-extensions.json";
    size_t length = strlen(staged_data_dir) + strlen(name) + 1;
    char *path = malloc(length);
    if (!path) return 0;
    snprintf(path, length, "%s%s", staged_data_dir, name);
    FILE *file = fopen(path, "r");
    free(path);
    if (!file) return 0;
    struct stat st;
    if (fstat(fileno(file), &st) != 0 || st.st_size < 0 ||
        st.st_size > 256u * 1024u) { fclose(file); return 0; }
    char *text = malloc((size_t)st.st_size + 1);
    if (!text) { fclose(file); return 0; }
    size_t got = fread(text, 1, (size_t)st.st_size, file);
    fclose(file);
    text[got] = 0;
    int found = 0;
    const char *cursor = text;
    while ((cursor = strstr(cursor, "\"path\"")) != NULL) {
        cursor += strlen("\"path\"");
        while (*cursor == ' ' || *cursor == '\t' || *cursor == '\n' ||
               *cursor == '\r' || *cursor == ':') ++cursor;
        if (*cursor != '"') break; /* malformed after a path key: fail closed */
        ++cursor;
        const char *start = cursor;
        while (*cursor && *cursor != '"' && *cursor != '\\') ++cursor;
        if (*cursor != '"') break;
        size_t entry_length = (size_t)(cursor - start);
        if (entry_length == strlen(relative) &&
            !strncmp(start, relative, entry_length)) { found = 1; break; }
        ++cursor;
    }
    free(text);
    return found;
}

static int dlopen_identity_allowed(const char *filename)
{
    /* dlopen(NULL) asks for the main program handle, not a file load. */
    if (!filename || !*filename) return 1;
    if (!staged_runtime_dir)
        /* The bridge records the roots before backend start; without them
         * no path-bearing load can be attributed to a staged identity. */
        return strchr(filename, '/') == NULL;
    char *canonical = canonical_candidate(filename);
    if (!canonical && !strchr(filename, '/')) {
        /* Bare names reach dlopen already expanded by PostgreSQL against
         * the pkglib search path; attribute them there. */
        size_t length = strlen(staged_runtime_dir) +
                        strlen("/lib/postgresql/") + strlen(filename) + 1;
        char *candidate = malloc(length);
        if (!candidate) return 0;
        snprintf(candidate, length, "%s/lib/postgresql/%s",
                 staged_runtime_dir, filename);
        canonical = canonical_candidate(candidate);
        free(candidate);
    }
    if (!canonical) return 0;
    size_t length = strlen(staged_runtime_dir) + strlen("/lib/postgresql") + 1;
    char *pkglib = malloc(length);
    if (!pkglib) { free(canonical); return 0; }
    snprintf(pkglib, length, "%s/lib/postgresql", staged_runtime_dir);
    char *canonical_pkglib = realpath(pkglib, NULL);
    free(pkglib);
    if (!canonical_pkglib) { free(canonical); return 0; }
    /* The file must lie directly inside pkglib (staging places libraries
     * exactly there), so compare the canonical directory prefix. */
    const char *slash = strrchr(canonical, '/');
    int allowed = 0;
    if (slash && (size_t)(slash - canonical) == strlen(canonical_pkglib) &&
        !strncmp(canonical, canonical_pkglib, (size_t)(slash - canonical))) {
        const char *base = slash + 1;
        if (!strcmp(base, "plpgsql.so") || !strcmp(base, "vector.so")) {
            allowed = 1; /* reviewed bundled modules: previous path */
        } else {
            size_t relative_length = strlen("lib/postgresql/") + strlen(base) + 1;
            char *relative = malloc(relative_length);
            if (relative) {
                snprintf(relative, relative_length, "lib/postgresql/%s", base);
                allowed = tracking_lists(relative);
                free(relative);
            }
        }
    }
    free(canonical_pkglib);
    free(canonical);
    return allowed;
}

void *__real_dlopen(const char *filename, int flags);
void *__wrap_dlopen(const char *filename, int flags)
{
    if (!dlopen_identity_allowed(filename)) { errno = EPERM; return NULL; }
    return __real_dlopen(filename, (flags & ~RTLD_GLOBAL) | RTLD_LOCAL);
}

int pginline_worker_isolate(const char *data_dir)
{
    (void)data_dir;
    /* Never use a chdir/restore fallback: host threads must keep their cwd.
     * Fail before PG startup if the sandbox does not permit CLONE_FS. */
    if (unshare(CLONE_FS | CLONE_FILES) != 0) return errno;
    /* The worker owns a COPY of the fd table. Do not retain duplicate
     * references to unrelated host sockets, files, pipes, or CLR handles.
     * Keep only its private stdio descriptors. The kernel closes the
     * worker's remaining private descriptors when the thread exits. */
    if (close_range(3u, UINT_MAX, 0) != 0) return errno;
    worker_locale = newlocale(LC_ALL_MASK, "C", (locale_t)0);
    if (!worker_locale) return errno;
    if (!uselocale(worker_locale)) return errno;
    return 0;
}

int pginline_worker_release(void)
{
    clear_staged_extension_roots();
    while (environment) {
        struct entry *e = environment;
        environment = e->next;
        free(e->name);
        free(e->value);
        free(e);
    }
    if (worker_locale) {
        (void)uselocale(LC_GLOBAL_LOCALE);
        freelocale(worker_locale);
        worker_locale = (locale_t)0;
    }
    return 0;
}
