/* Emulate the exact System V semaphore subset used by the pinned
 * PostgreSQL single-owner backend. No global kernel semaphore lookup,
 * creation, recycling or deletion. Parallel/multiprocess PG is outside
 * the contract. A blocking operation that cannot succeed on this owner
 * fails instead of pretending to acquire a lock or waiting forever.
 *
 * syslog is archive-local stderr diagnostics; external command fallback
 * is denied. The native trampoline contains explicit _exit only while
 * active; arbitrary abort/native faults remain process-fatal.
 */
#include "darwin_process.h"
#include <errno.h>
#include <limits.h>
#include <stdbool.h>
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#define PRIVATE_SEM_MAX 32767
#define PRIVATE_SET_MAX 32767

typedef struct {
    int value;
    pid_t last_pid;
} private_sem;
typedef struct private_set {
    struct private_set *next;
    key_t key;
    int id, size;
    private_sem members[];
} private_set;

static _Thread_local bool active;
static _Thread_local private_set *sets;
static _Thread_local int next_id;
static _Thread_local pginline_darwin_process_counts counts;

extern int pgl_tramp_top;
extern void pgl_native_exit(int status);

int pginline_darwin_process_begin(void)
{
    if (active || sets) { errno = EBUSY; return -1; }
    /* This is a private numeric namespace, not a Darwin IPC ID. */
    next_id = INT_MAX / 2;
    memset(&counts, 0, sizeof(counts));
    active = true;
    return 0;
}
int pginline_darwin_process_end(pginline_darwin_process_counts *out)
{
    if (!active) { errno = EPERM; return -1; }
    while (sets) {
        private_set *item = sets;
        sets = item->next;
        free(item);
        ++counts.sets_removed;
        ++counts.sets_cleanup;
    }
    if (out) *out = counts;
    active = false;
    return 0;
}

static int reject(int error)
{
    ++counts.rejected;
    errno = error;
    return -1;
}

static private_set **find_id(int id)
{
    for (private_set **link = &sets; *link; link = &(*link)->next)
        if ((*link)->id == id) return link;
    return NULL;
}

int pginline_darwin_redirect_semget(key_t key, int nsems, int flags)
{
    if (!active) return reject(EPERM);
    if (nsems < 0 || nsems > PRIVATE_SET_MAX ||
        (flags & ~(IPC_CREAT | IPC_EXCL | 0777))) return reject(EINVAL);
    if (key != IPC_PRIVATE) {
        for (private_set *p = sets; p; p = p->next) {
            if (p->key != key) continue;
            if ((flags & IPC_CREAT) && (flags & IPC_EXCL)) return reject(EEXIST);
            if (nsems > p->size) return reject(EINVAL);
            return p->id;
        }
        if (!(flags & IPC_CREAT)) return reject(ENOENT);
    }
    if (!nsems || next_id == INT_MAX) return reject(nsems ? ENOSPC : EINVAL);
    if ((size_t)nsems > (SIZE_MAX - sizeof(private_set)) / sizeof(private_sem))
        return reject(ENOMEM);
    private_set *p = calloc(1, sizeof(*p) + (size_t)nsems * sizeof(private_sem));
    if (!p) return -1;
    p->key = key;
    p->id = next_id++;
    p->size = nsems;
    p->next = sets;
    sets = p;
    ++counts.sets_created;
    return p->id;
}

int pginline_darwin_redirect_semctl(int id, int index, int command, ...)
{
    if (!active) return reject(EPERM);
    private_set **link = find_id(id);
    if (!link) return reject(EINVAL);
    private_set *p = *link;
    ++counts.controls;
    if (command == IPC_RMID) {
        *link = p->next;
        free(p);
        ++counts.sets_removed;
        return 0;
    }
    if (index < 0 || index >= p->size) return reject(EINVAL);
    private_sem *sem = &p->members[index];
    switch (command) {
        case GETVAL: return sem->value;
        case GETPID: return (int)sem->last_pid;
        case SETVAL: {
            va_list args;
            va_start(args, command);
            union semun argument = va_arg(args, union semun);
            va_end(args);
            if (argument.val < 0 || argument.val > PRIVATE_SEM_MAX)
                return reject(ERANGE);
            sem->value = argument.val;
            sem->last_pid = getpid();
            return 0;
        }
        default: return reject(ENOTSUP);
    }
}

int pginline_darwin_redirect_semop(int id, struct sembuf *ops, size_t nops)
{
    if (!active) return reject(EPERM);
    private_set **link = find_id(id);
    if (!link) return reject(EINVAL);
    /* All three pinned PG callers issue a single operation, with either
     * no flags or IPC_NOWAIT. Reject other contracts before mutation. */
    if (nops != 1 || !ops || (ops[0].sem_flg & ~IPC_NOWAIT))
        return reject(ENOTSUP);
    private_set *p = *link;
    if (ops[0].sem_num >= p->size) return reject(EINVAL);
    private_sem *sem = &p->members[ops[0].sem_num];
    int delta = ops[0].sem_op;
    int value = sem->value + delta;
    if ((delta == 0 && sem->value != 0) || value < 0) {
        ++counts.would_block;
        errno = (ops[0].sem_flg & IPC_NOWAIT) ? EAGAIN : EDEADLK;
        return -1;
    }
    if (value > PRIVATE_SEM_MAX) return reject(ERANGE);
    sem->value = value;
    sem->last_pid = getpid();
    ++counts.operations;
    return 0;
}

/* Never touch the process-wide syslog identity or connection. The
 * embedded diagnostic sink is currently stderr, as for other PG logs. */
void pginline_darwin_redirect_openlog(const char *ident, int option, int facility)
{
    (void)ident; (void)option; (void)facility;
    if (active) ++counts.logging;
}
void pginline_darwin_redirect_closelog(void)
{
    if (active) ++counts.logging;
}
void pginline_darwin_redirect_syslog(int priority, const char *format, ...)
{
    (void)priority;
    if (!active || !format) return;
    int saved = errno;
    ++counts.logging;
    va_list args;
    va_start(args, format);
    flockfile(stderr);
    fputs("PgInline: ", stderr);
    errno = saved;
    vfprintf(stderr, format, args);
    fputc('\n', stderr);
    funlockfile(stderr);
    va_end(args);
    errno = saved;
}

FILE *pginline_darwin_redirect_popen(const char *command, const char *mode)
{
    (void)command; (void)mode;
    ++counts.program_denied;
    errno = EPERM;
    return NULL;
}
int pginline_darwin_redirect_pclose(FILE *stream)
{
    (void)stream;
    ++counts.program_denied;
    errno = EPERM;
    return -1;
}

_Noreturn void pginline_darwin_redirect__exit(int status)
{
    /* A jump is legal only inside the owner's active native trampoline.
     * Outside it, a broken native invariant is fatal; never cross CLR. */
    if (active && pgl_tramp_top >= 0) {
        ++counts.contained_exits;
        pgl_native_exit(status & 255);
    }
    abort();
}
