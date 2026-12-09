/* Only the common native bridge uses this small thread/lock abstraction.
 * Windows needs an explicit stack reservation: a CLR caller's default
 * thread stack is not necessarily large enough for a PostgreSQL backend. */
#ifndef PGINLINE_WORKER_THREAD_H
#define PGINLINE_WORKER_THREAD_H
#ifdef _WIN32
#include <winsock2.h>
#include <windows.h>
#include <process.h>
#include <errno.h>
#include <stdlib.h>

typedef SRWLOCK pginline_mutex;
typedef CONDITION_VARIABLE pginline_cond;
typedef HANDLE pginline_thread;
#define PGINLINE_MUTEX_INIT SRWLOCK_INIT
#define PGINLINE_COND_INIT CONDITION_VARIABLE_INIT
static inline void pginline_mutex_lock(pginline_mutex *lock) { AcquireSRWLockExclusive(lock); }
static inline void pginline_mutex_unlock(pginline_mutex *lock) { ReleaseSRWLockExclusive(lock); }
static inline void pginline_cond_wait(pginline_cond *cond,pginline_mutex *lock)
{
    /* Infinite wait on a valid private SRWLOCK has no normal error path. */
    if (!SleepConditionVariableSRW(cond,lock,INFINITE,0)) abort();
}
static inline void pginline_cond_broadcast(pginline_cond *cond) { WakeAllConditionVariable(cond); }

struct pginline_thread_start {
    void *(*entry)(void *);
    void *argument;
};
static unsigned __stdcall pginline_thread_trampoline(void *state)
{
    struct pginline_thread_start start = *(struct pginline_thread_start *)state;
    free(state);
    start.entry(start.argument);
    return 0;
}
static inline int pginline_thread_create(pginline_thread *thread,void *(*entry)(void *),void *argument)
{
    struct pginline_thread_start *start = malloc(sizeof(*start));
    if (!start) return ENOMEM;
    *start = (struct pginline_thread_start){entry,argument};
    *thread = (HANDLE)_beginthreadex(NULL,8u*1024u*1024u,pginline_thread_trampoline,
                                    start,STACK_SIZE_PARAM_IS_A_RESERVATION,NULL);
    if (!*thread) {
        int error = errno;
        free(start);
        return error ? error : EAGAIN;
    }
    return 0;
}
static inline void pginline_thread_join(pginline_thread thread)
{
    if (WaitForSingleObject(thread,INFINITE) != WAIT_OBJECT_0) abort();
    CloseHandle(thread);
}
#else
#include <pthread.h>
typedef pthread_mutex_t pginline_mutex;
typedef pthread_cond_t pginline_cond;
typedef pthread_t pginline_thread;
#define PGINLINE_MUTEX_INIT PTHREAD_MUTEX_INITIALIZER
#define PGINLINE_COND_INIT PTHREAD_COND_INITIALIZER
#define pginline_mutex_lock pthread_mutex_lock
#define pginline_mutex_unlock pthread_mutex_unlock
#define pginline_cond_wait pthread_cond_wait
#define pginline_cond_broadcast pthread_cond_broadcast
#ifdef __APPLE__
/* Darwin's default secondary-thread stack is much smaller than a
 * PostgreSQL backend needs. Keep this an engine-owned 8 MiB stack. */
static inline int pginline_thread_create(pginline_thread *thread, void *(*entry)(void *), void *argument)
{
    pthread_attr_t attr;
    int rc = pthread_attr_init(&attr);
    if (rc) return rc;
    rc = pthread_attr_setstacksize(&attr, 8u * 1024u * 1024u);
    if (!rc) rc = pthread_create(thread, &attr, entry, argument);
    pthread_attr_destroy(&attr);
    return rc;
}
#else
#define pginline_thread_create(t,f,a) pthread_create((t),NULL,(f),(a))
#endif
#define pginline_thread_join(t) pthread_join((t),NULL)
#endif
#endif
