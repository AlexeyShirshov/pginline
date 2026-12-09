/* Windows in-process signal/timer replacement for the private PG archive.
 * The original standalone source build remains untouched. PostgreSQL's
 * signal actions run on the engine thread; the timer worker only queues
 * SIGALRM. No named pipe, console handler or process termination is used.
 */
#include "postgres.h"
#include "libpq/pqsignal.h"
#include <process.h>

volatile int pg_signal_queue;
int pg_signal_mask;
HANDLE pgwin32_signal_event;
HANDLE pgwin32_initial_signal_pipe = INVALID_HANDLE_VALUE;

static CRITICAL_SECTION signal_lock;
static struct sigaction actions[PG_SIGNAL_COUNT];
static bool initialized;
static HANDLE timer_stop, timer_changed, timer_thread;
static CRITICAL_SECTION timer_lock;
static bool timer_initialized, timer_armed;
static ULONGLONG deadline;

void pgwin32_signal_initialize(void)
{
    if (initialized)
        elog(FATAL, "duplicate embedded Windows signal initialization");
    InitializeCriticalSection(&signal_lock);
    for (int i = 0; i < PG_SIGNAL_COUNT; ++i) {
        actions[i].sa_handler = SIG_DFL;
        actions[i].sa_mask = 0;
        actions[i].sa_flags = 0;
    }
    pg_signal_queue = pg_signal_mask = 0;
    pgwin32_signal_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!pgwin32_signal_event) {
        DeleteCriticalSection(&signal_lock);
        elog(FATAL, "could not create private Windows signal event");
    }
    initialized = true;
}

void pg_queue_signal(int signum)
{
    if (!initialized || signum <= 0 || signum >= PG_SIGNAL_COUNT) return;
    EnterCriticalSection(&signal_lock);
    pg_signal_queue |= sigmask(signum);
    SetEvent(pgwin32_signal_event);
    LeaveCriticalSection(&signal_lock);
}

void pgwin32_dispatch_queued_signals(void)
{
    if (!initialized) return;
    EnterCriticalSection(&signal_lock);
    int pending;
    while ((pending = UNBLOCKED_SIGNAL_QUEUE()) != 0) {
        int i;
        for (i = 1; i < PG_SIGNAL_COUNT; ++i)
            if (pending & sigmask(i)) break;
        if (i == PG_SIGNAL_COUNT) break;
        struct sigaction act = actions[i];
        pg_signal_queue &= ~sigmask(i);
        if (act.sa_handler == SIG_DFL || act.sa_handler == SIG_IGN ||
            act.sa_handler == SIG_ERR) continue;
        sigset_t old = pg_signal_mask;
        pg_signal_mask |= act.sa_mask;
        if (!(act.sa_flags & SA_NODEFER)) pg_signal_mask |= sigmask(i);
        LeaveCriticalSection(&signal_lock);
        act.sa_handler(i);
        EnterCriticalSection(&signal_lock);
        pg_signal_mask = old;
    }
    ResetEvent(pgwin32_signal_event);
    LeaveCriticalSection(&signal_lock);
}

int pqsigprocmask(int how,const sigset_t *set,sigset_t *old)
{
    if (old) *old = pg_signal_mask;
    if (!set) return 0;
    switch (how) {
        case SIG_BLOCK: pg_signal_mask |= *set; break;
        case SIG_UNBLOCK: pg_signal_mask &= ~*set; break;
        case SIG_SETMASK: pg_signal_mask = *set; break;
        default: errno = EINVAL; return -1;
    }
    pgwin32_dispatch_queued_signals();
    return 0;
}
int pqsigaction(int signum,const struct sigaction *act,struct sigaction *old)
{
    if (signum < 0 || signum >= PG_SIGNAL_COUNT) { errno = EINVAL; return -1; }
    if (old) *old = actions[signum];
    if (act) actions[signum] = *act;
    return 0;
}
void pg_usleep(long microsec)
{
    DWORD ms = microsec <= 500 ? 1 : (DWORD)(((int64)microsec + 999) / 1000);
    if (!initialized) { SleepEx(ms,FALSE); return; }
    if (WaitForSingleObject(pgwin32_signal_event,ms) == WAIT_OBJECT_0) {
        pgwin32_dispatch_queued_signals();
        errno = EINTR;
    }
}
HANDLE pgwin32_create_signal_listener(pid_t pid)
{
    (void)pid;
    errno = EPERM;
    SetLastError(ERROR_ACCESS_DENIED);
    return INVALID_HANDLE_VALUE;
}
int pgkill(int pid,int signum)
{
    if (pid <= 0 || signum < 0 || signum >= PG_SIGNAL_COUNT) {
        errno = EINVAL; return -1;
    }
    if ((DWORD)pid == GetCurrentProcessId()) {
        if (!signum) return 0;
        if (signum == SIGKILL || !initialized) { errno = EPERM; return -1; }
        pg_queue_signal(signum);
        return 0;
    }
    if (signum != 0) { errno = EPERM; return -1; }
    HANDLE process = OpenProcess(SYNCHRONIZE,FALSE,(DWORD)pid);
    if (!process) {
        errno = GetLastError() == ERROR_ACCESS_DENIED ? EPERM : ESRCH;
        return -1;
    }
    DWORD state = WaitForSingleObject(process,0);
    CloseHandle(process);
    if (state == WAIT_TIMEOUT) return 0;
    errno = ESRCH;
    return -1;
}

static unsigned __stdcall timer_worker(void *unused)
{
    (void)unused;
    HANDLE events[2] = {timer_stop,timer_changed};
    for (;;) {
        EnterCriticalSection(&timer_lock);
        ULONGLONG now = GetTickCount64();
        if (timer_armed && now >= deadline) {
            timer_armed = false;
            pg_queue_signal(SIGALRM);
        }
        ULONGLONG left = timer_armed ? deadline - now : 0;
        DWORD wait = !timer_armed ? INFINITE :
            left >= (ULONGLONG)(INFINITE - 1) ? INFINITE - 1 : (DWORD)left;
        ResetEvent(timer_changed);
        LeaveCriticalSection(&timer_lock);
        DWORD result = WaitForMultipleObjects(2,events,FALSE,wait);
        if (result == WAIT_OBJECT_0) return 0;
        if (result != WAIT_OBJECT_0+1 && result != WAIT_TIMEOUT) return 1;
    }
}
static bool start_timer(void)
{
    if (timer_initialized) return true;
    timer_stop = CreateEventW(NULL,TRUE,FALSE,NULL);
    timer_changed = CreateEventW(NULL,TRUE,FALSE,NULL);
    if (!timer_stop || !timer_changed) goto failed;
    InitializeCriticalSection(&timer_lock);
    timer_armed = false;
    timer_thread = (HANDLE)_beginthreadex(NULL,0,timer_worker,NULL,0,NULL);
    if (!timer_thread) {
        DeleteCriticalSection(&timer_lock);
        goto failed;
    }
    timer_initialized = true;
    return true;
failed:
    if (timer_stop) CloseHandle(timer_stop);
    if (timer_changed) CloseHandle(timer_changed);
    timer_stop = timer_changed = NULL;
    errno = EIO;
    return false;
}

/* Match the pinned native COPT -Dsetitimer=pgl_native_setitimer.
 * The timer thread is library-owned, joined, and never runs PG handlers. */
int pgl_native_setitimer(int which,const struct itimerval *value,struct itimerval *old)
{
    if (which != ITIMER_REAL || !value ||
        value->it_interval.tv_sec || value->it_interval.tv_usec ||
        value->it_value.tv_sec < 0 || value->it_value.tv_usec < 0 ||
        value->it_value.tv_usec >= 1000000 || !initialized) {
        errno = EINVAL; return -1;
    }
    ULONGLONG delay = (ULONGLONG)value->it_value.tv_sec * 1000 +
        ((ULONGLONG)value->it_value.tv_usec + 999)/1000;
    if (old) memset(old,0,sizeof(*old));
    if (!timer_initialized && !delay) return 0;
    if (!start_timer()) return -1;
    EnterCriticalSection(&timer_lock);
    ULONGLONG now = GetTickCount64();
    if (old && timer_armed && deadline > now) {
        ULONGLONG left = deadline - now;
        old->it_value.tv_sec = (long)(left / 1000);
        old->it_value.tv_usec = (long)((left % 1000)*1000);
    }
    timer_armed = delay != 0;
    deadline = now + delay;
    SetEvent(timer_changed);
    LeaveCriticalSection(&timer_lock);
    return 0;
}

bool pginline_win_signals_shutdown(void);
bool pginline_win_signals_shutdown(void)
{
    bool ok = true;
    if (timer_initialized) {
        if (!SetEvent(timer_stop) || WaitForSingleObject(timer_thread,10000) != WAIT_OBJECT_0)
            return false;
        DWORD code;
        ok = GetExitCodeThread(timer_thread,&code) && code == 0;
        if (!CloseHandle(timer_thread)) ok = false;
        if (!CloseHandle(timer_stop)) ok = false;
        if (!CloseHandle(timer_changed)) ok = false;
        DeleteCriticalSection(&timer_lock);
        timer_initialized = false;
        timer_thread = timer_stop = timer_changed = NULL;
    }
    if (initialized) {
        if (!CloseHandle(pgwin32_signal_event)) ok = false;
        pgwin32_signal_event = NULL;
        DeleteCriticalSection(&signal_lock);
        pg_signal_mask = pg_signal_queue = 0;
        initialized = false;
    }
    return ok;
}
