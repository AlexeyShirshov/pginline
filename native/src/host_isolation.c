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
#include <sys/time.h>
#include <unistd.h>

/* GNU linker wraps references from the static engine archive only, not host
 * or libc calls. Unreviewed shared-library extensions are outside this contract.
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
 * inter-extension global symbol lookup is outside the embedded contract. */
void *__real_dlopen(const char *filename, int flags);
void *__wrap_dlopen(const char *filename, int flags)
{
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
