/* Archive-local signal routing. Never install a host handler or timer.
 * PostgreSQL handlers run only on the engine owner, at cooperative polls. */
#include "darwin_signals.h"
#include <errno.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <string.h>
#include <sys/time.h>
#include <time.h>
#include <unistd.h>

static _Thread_local bool active, armed;
static _Thread_local uint64_t deadline;
static _Thread_local sigset_t mask;
static _Thread_local struct sigaction actions[NSIG];
static _Thread_local pginline_darwin_signal_counts counts;

static int now_us(uint64_t *out)
{
    struct timespec now;
    if (clock_gettime(CLOCK_MONOTONIC, &now)) return -1;
    *out = (uint64_t)now.tv_sec * UINT64_C(1000000) + (uint64_t)now.tv_nsec / 1000;
    return 0;
}

int pginline_darwin_signals_begin(void)
{
    if (active) { errno = EBUSY; return -1; }
    memset(actions, 0, sizeof(actions));
    for (int i = 1; i < NSIG; ++i) {
        actions[i].sa_handler = SIG_DFL;
        sigemptyset(&actions[i].sa_mask);
    }
    sigemptyset(&mask);
    armed = false;
    deadline = 0;
    memset(&counts, 0, sizeof(counts));
    active = true;
    return 0;
}

int pginline_darwin_signals_end(pginline_darwin_signal_counts *out)
{
    if (!active) { errno = EPERM; return -1; }
    if (out) *out = counts;
    armed = active = false;
    deadline = 0;
    memset(actions, 0, sizeof(actions));
    sigemptyset(&mask);
    return 0;
}

int pginline_darwin_redirect_sigaction(int sig, const struct sigaction *act,
                                      struct sigaction *old)
{
    if (!active || sig <= 0 || sig >= NSIG || sig == SIGKILL || sig == SIGSTOP) {
        errno = EINVAL; return -1;
    }
    if (act && (act->sa_flags & SA_SIGINFO)) { errno = ENOTSUP; return -1; }
    struct sigaction prior = actions[sig];
    if (act) actions[sig] = *act;
    if (old) *old = prior;
    ++counts.actions;
    return 0;
}

int pginline_darwin_redirect_sigprocmask(int how, const sigset_t *set, sigset_t *old)
{
    if (!active) { errno = EPERM; return -1; }
    sigset_t prior = mask;
    if (set) {
        sigset_t next = *set;
        if (how == SIG_SETMASK) mask = next;
        else if (how == SIG_BLOCK || how == SIG_UNBLOCK) {
            for (int i = 1; i < NSIG; ++i)
                if (sigismember(&next, i) == 1) {
                    if (how == SIG_BLOCK) sigaddset(&mask, i);
                    else sigdelset(&mask, i);
                }
        } else { errno = EINVAL; return -1; }
        sigdelset(&mask, SIGKILL);
        sigdelset(&mask, SIGSTOP);
    }
    if (old) *old = prior;
    ++counts.masks;
    return 0;
}

int pginline_darwin_redirect_kill(pid_t pid, int sig)
{
    if (!active || pid <= 0 || sig < 0 || sig >= NSIG) {
        errno = EINVAL; return -1;
    }
    if (sig == 0) return kill(pid, 0);
    /* SetLatch already sets its flag. Only the owner runs PG code and
     * checks that flag; no process SIGURG is needed for its own wakeup. */
    if (pid == getpid() && sig == SIGURG) {
        ++counts.wakeups;
        return 0;
    }
    ++counts.denied;
    errno = EPERM;
    return -1;
}

int pginline_darwin_redirect_raise(int sig)
{
    if (sig <= 0) { errno = EINVAL; return -1; }
    return pginline_darwin_redirect_kill(getpid(), sig);
}

int pginline_darwin_redirect_setitimer(int which, const struct itimerval *value,
                                      struct itimerval *old)
{
    if (!active || which != ITIMER_REAL || !value ||
        value->it_interval.tv_sec || value->it_interval.tv_usec ||
        value->it_value.tv_sec < 0 || value->it_value.tv_usec < 0 ||
        value->it_value.tv_usec >= 1000000) {
        errno = EINVAL; return -1;
    }
    uint64_t now;
    if (now_us(&now)) return -1;
    uint64_t sec = (uint64_t)value->it_value.tv_sec, usec = (uint64_t)value->it_value.tv_usec;
    if (now > UINT64_MAX-usec || sec > (UINT64_MAX-now-usec)/UINT64_C(1000000)) {
        errno = EOVERFLOW; return -1;
    }
    uint64_t delay = sec * UINT64_C(1000000) + usec;
    if (old) {
        uint64_t left = armed && deadline > now ? deadline - now : 0;
        memset(old, 0, sizeof(*old));
        old->it_value.tv_sec = (time_t)(left / UINT64_C(1000000));
        old->it_value.tv_usec = (suseconds_t)(left % UINT64_C(1000000));
    }
    armed = delay != 0;
    deadline = now + delay;
    if (armed) ++counts.arms;
    return 0;
}

void pginline_darwin_signals_snapshot(pginline_darwin_signal_counts *out)
{
    if (out) *out = counts;
}

void pginline_darwin_poll_signals(void)
{
    if (!active || !armed || sigismember(&mask, SIGALRM) == 1) return;
    uint64_t now;
    if (now_us(&now) || now < deadline) return;
    armed = false;
    ++counts.fires;
    struct sigaction act = actions[SIGALRM];
    if (act.sa_handler != SIG_DFL && act.sa_handler != SIG_IGN && act.sa_handler != SIG_ERR)
        act.sa_handler(SIGALRM);
}
