/* DIAGNOSTIC (S6 sender-side capture investigation, REVERT after capture
 * by deleting this file with the diagnostic chain): LD_PRELOAD sender
 * logger for SIGRTMIN-family signals. Interposes ONLY the fixed-arity
 * tgkill / pthread_kill / raise / kill (round 30b: the variadic syscall()
 * interposer was REMOVED; sends via the libc syscall() function or raw
 * inline syscall instructions therefore evade this shim — stated
 * residual; libcoreclr imports pthread_kill via PLT (probed), so runtime
 * suspension sends are expected to cross here).
 * Logs ONLY signals 34..36 (SIGRTMIN..+2) to fd 2 (log-before-forward:
 * records ATTEMPTS; correlation distinguishes delivered-vs-attempted),
 * then forwards EVERY call faithfully. Signal dispositions are never
 * touched: this file contains no signal-action installation code, and
 * the diagnostic bridge carries milestones only.
 * Logging is gated by PGINLINE_DIAG_ABORT_TRACE=1 (read once at init;
 * same-binary env-unset control is a pure pass-through with zero
 * diagnostic output). pthread_kill target-TID resolution order: soft
 * dlsym pthread_gettid_np (absent on some glibc builds — a direct
 * reference breaks loading, diagnosed rounds 29/30b) -> create-map
 * (pthread_create trampoline records the exact SYS_gettid of each new
 * thread at start) -> unresolved (-1 + raw pthread_t line; never a
 * match). No descriptor fields are read. */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <pthread.h>
#include <sched.h>
#include <stdio.h>
#include <signal.h>
#include <stdlib.h>
#include <string.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <time.h>
#include <unistd.h>

typedef int (*tgkill_fn)(pid_t, pid_t, int);
typedef int (*pthread_kill_fn)(pthread_t, int);
typedef int (*kill_fn)(pid_t, int);
typedef int (*raise_fn)(int);
typedef pid_t (*pthread_gettid_np_fn)(pthread_t);

static tgkill_fn real_tgkill;
static pthread_kill_fn real_pthread_kill;
static kill_fn real_kill_fn;
static raise_fn real_raise_fn;
static pthread_gettid_np_fn real_pthread_gettid_np;

/* Thread map (rounds 30b-38): pthread_create is interposed with a
 * trampoline start routine that records (pthread_t -> SYS_gettid) at
 * thread start into 512 fixed atomic slots {seq, key, packed}, where
 * packed = (generation<<32)|tid. Slot invariant: key==0 iff the slot
 * is EMPTY (packed==0, seq even). Writers claim a slot by CAS-ing key
 * 0->handle (see insert below); only the key owner ever writes seq or
 * packed for that slot. The trampoline unregisters BEFORE returning
 * to glibc thread exit, i.e. before the thread descriptor can be
 * freed and its handle reused, so a reused handle can only find an
 * empty slot or its NEW owner's publication — never a retired tid.
 * Lookup is bounded-probe and lock-free (no locks, no malloc): safe
 * in signal-handler and fork-child pre-exec contexts. Main thread
 * registers at constructor. */
typedef int (*pthread_create_fn)(pthread_t *, const pthread_attr_t *,
                                 void *(*)(void *), void *);
static pthread_create_fn real_pthread_create;
#define SHIM_MAP_SLOTS 512
/* Slot publication is seqlock-guarded (round 34 reader ordering):
 * the key owner brackets packed stores with seq odd->even (release
 * publish); readers load seq(acquire), take an acquire fence, load
 * key+packed relaxed, take a second acquire fence, then re-load seq
 * and accept only a stable even snapshot with matching key and
 * nonzero gen/tid — one consistent publication, never a mixture
 * across a slot hand-off (any hand-off bumps seq twice). */
struct shim_slot {
    _Atomic(unsigned long) seq;
    _Atomic(unsigned long) key;
    _Atomic(unsigned long) packed;
};
static struct shim_slot shim_map[SHIM_MAP_SLOTS];
static _Atomic(unsigned long) shim_gen_counter = 1;
static pid_t shim_main_tid = 0;
static int shim_gate_on = 0;

/* Lock-free proof bound to the ACTUAL slot field types (seq/key/packed
 * are unsigned long; guard/main tid are int-sized): the build fails
 * loud on any target lacking lock-free atomics for these types. */
_Static_assert(__atomic_always_lock_free(sizeof(unsigned long), &shim_map[0].seq),
               "pgdiag seqlock seq atomic must be lock-free");
_Static_assert(__atomic_always_lock_free(sizeof(unsigned long), &shim_map[0].key),
               "pgdiag slot key atomic must be lock-free");
_Static_assert(__atomic_always_lock_free(sizeof(unsigned long), &shim_map[0].packed),
               "pgdiag slot packed atomic must be lock-free");
_Static_assert(__atomic_always_lock_free(sizeof(int), &shim_main_tid),
               "pgdiag atomic ints must be lock-free");

struct shim_trampoline {
    void *(*start)(void *);
    void *arg;
    int slot;
    unsigned long gen;
};

static unsigned shim_hash(pthread_t thread)
{
    unsigned long v = (unsigned long)thread;
    return (unsigned)((v >> 4) ^ (v >> 13)) & (SHIM_MAP_SLOTS - 1);
}

static void shim_mapfull_marker(void)
{
    if (!shim_gate_on)
        return; /* env gate off: zero diagnostic output */
    const char msg[] = "PGDIAG-SEND-MAPFULL table-full thread-unrecorded\n";
    ssize_t w = write(2, msg, sizeof(msg) - 1);
    (void)w;
}

static int shim_hold_ms = 0; /* PGDIAG_HOLD_WRITER_MS knob (preflight only) */

/* Key-CAS claim insert (round 38, normal context only). A slot is
 * claimed ONLY by CAS-ing key 0->self (ACQ_REL); the CAS winner owns
 * the slot exclusively and brackets its packed store with seq
 * odd->even (release publish). Foreign-owned slots are skipped by
 * peek WITHOUT touching seq or packed, and a key CAS attempted on an
 * occupied slot simply fails — a foreign probe therefore never
 * claims (never owns odd seq on) another thread's slot. Refresh of
 * our own published slot takes the same seq bracket via seq CAS;
 * an odd seq there (abandoned by a cancelled same-handle predecessor,
 * unreadable to lookups) makes us probe on to a fresh slot instead.
 * Table full => MAPFULL loud marker (gated) + unrecorded (lookups
 * unresolved, safe). */
static int shim_map_insert(pthread_t self, pid_t tid, unsigned long *gen_out)
{
    unsigned long gen = __atomic_fetch_add(&shim_gen_counter, 1, __ATOMIC_RELAXED);
    unsigned long packed = (gen << 32) | (unsigned long)(unsigned int)tid;
    unsigned start = shim_hash(self);
    for (unsigned probe = 0; probe < SHIM_MAP_SLOTS; probe++) {
        unsigned idx = (start + probe) & (SHIM_MAP_SLOTS - 1);
        unsigned long peek_key = __atomic_load_n(&shim_map[idx].key, __ATOMIC_ACQUIRE);
        if (peek_key != 0 && peek_key != (unsigned long)self)
            continue; /* foreign-owned: probe on, seq/packed untouched */
        if (peek_key == (unsigned long)self) {
            /* Refresh our own publication under the seq bracket. */
            unsigned long s = __atomic_load_n(&shim_map[idx].seq, __ATOMIC_ACQUIRE);
            if (s & 1UL)
                continue; /* abandoned odd (unreadable): use a fresh slot */
            unsigned long exp = s;
            if (!__atomic_compare_exchange_n(&shim_map[idx].seq, &exp, s + 1, 0,
                                             __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
                continue;
            if (shim_hold_ms > 0) {
                struct timespec hts = {shim_hold_ms / 1000,
                                       (long)(shim_hold_ms % 1000) * 1000000L};
                nanosleep(&hts, NULL);
            }
            __atomic_store_n(&shim_map[idx].packed, packed, __ATOMIC_RELEASE);
            __atomic_fetch_add(&shim_map[idx].seq, 1, __ATOMIC_RELEASE);
            if (gen_out)
                *gen_out = gen;
            return (int)idx;
        }
        unsigned long exp_key = 0;
        if (!__atomic_compare_exchange_n(&shim_map[idx].key, &exp_key,
                                         (unsigned long)self, 0,
                                         __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
            continue; /* lost the empty slot (or it was just published) */
        /* Key won: exclusive ownership. EMPTY invariant gives even seq;
         * if that is ever violated, release the key untouched. */
        unsigned long s = __atomic_load_n(&shim_map[idx].seq, __ATOMIC_ACQUIRE);
        if ((s & 1UL) ||
            !__atomic_compare_exchange_n(&shim_map[idx].seq, &s, s + 1, 0,
                                         __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            __atomic_store_n(&shim_map[idx].key, 0, __ATOMIC_RELEASE);
            continue;
        }
        if (shim_hold_ms > 0) {
            struct timespec hts = {shim_hold_ms / 1000,
                                   (long)(shim_hold_ms % 1000) * 1000000L};
            nanosleep(&hts, NULL);
        }
        __atomic_store_n(&shim_map[idx].packed, packed, __ATOMIC_RELEASE);
        __atomic_fetch_add(&shim_map[idx].seq, 1, __ATOMIC_RELEASE);
        if (gen_out)
            *gen_out = gen;
        return (int)idx;
    }
    shim_mapfull_marker();
    return -1;
}

/* Retire our publication (normal context: trampoline return or
 * cleanup handler). Deterministic by construction: only the key
 * owner ever writes seq/packed on an occupied slot (foreign probers
 * skip by peek and their key CAS fails while key!=0; a new claimant
 * can win the key only after our final key:=0 store below). We
 * therefore take the seq bracket directly — no retry loop is needed
 * and retirement cannot be deferred by a colliding probe. Order:
 * seq odd -> packed:=0 -> seq even (release) -> key:=0 (release).
 * Lookups overlapping retirement see odd seq, or packed==0, or a
 * changed seq — never the retired tid once this returns, and the
 * trampoline returns only after this, i.e. before handle reuse. A
 * generation mismatch (newer owner) leaves the slot untouched. */
static void shim_map_unregister_gen(int idx, unsigned long gen)
{
    if (idx < 0)
        return;
    unsigned long s1 = __atomic_load_n(&shim_map[idx].seq, __ATOMIC_ACQUIRE);
    if (s1 & 1UL)
        return; /* unreadable odd slot (abandoned): nothing readable to retire */
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    unsigned long packed = __atomic_load_n(&shim_map[idx].packed, __ATOMIC_RELAXED);
    unsigned long key = __atomic_load_n(&shim_map[idx].key, __ATOMIC_RELAXED);
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    unsigned long s2 = __atomic_load_n(&shim_map[idx].seq, __ATOMIC_ACQUIRE);
    if (s1 != s2 || key == 0 || (packed >> 32) != gen)
        return; /* changed hands or superseded: newer owner preserved */
    unsigned long exp = s1;
    if (!__atomic_compare_exchange_n(&shim_map[idx].seq, &exp, s1 + 1, 0,
                                     __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
        return; /* unreachable by the ownership argument above */
    __atomic_store_n(&shim_map[idx].packed, 0, __ATOMIC_RELEASE);
    __atomic_fetch_add(&shim_map[idx].seq, 1, __ATOMIC_RELEASE);
    __atomic_store_n(&shim_map[idx].key, 0, __ATOMIC_RELEASE);
}

static void shim_cleanup_unregister(void *arg)
{
    struct shim_trampoline *tr = (struct shim_trampoline *)arg;
    shim_map_unregister_gen(tr->slot, tr->gen);
}

static void *shim_thread_trampoline(void *arg)
{
    struct shim_trampoline *tr = (struct shim_trampoline *)arg;
    pthread_t self = pthread_self();
    pid_t tid = (pid_t)syscall(SYS_gettid);
    unsigned long gen = 0;
    tr->slot = shim_map_insert(self, tid, &gen);
    tr->gen = gen;
    void *(*start)(void *) = tr->start;
    void *start_arg = tr->arg;
    void *ret;
    pthread_cleanup_push(shim_cleanup_unregister, tr);
    ret = start(start_arg);
    pthread_cleanup_pop(0);
    shim_map_unregister_gen(tr->slot, tr->gen);
    return ret;
}

static long shim_lookup_tid(pthread_t thread)
{
    unsigned long target = (unsigned long)thread;
    unsigned start = shim_hash(thread);
    for (unsigned probe = 0; probe < SHIM_MAP_SLOTS; probe++) {
        unsigned idx = (start + probe) & (SHIM_MAP_SLOTS - 1);
        unsigned long s1 = __atomic_load_n(&shim_map[idx].seq, __ATOMIC_ACQUIRE);
        if (s1 & 1UL)
            continue; /* writer active: no consistent snapshot here */
        /* Ordering (round 34): acquire fence after s1, payload loads
         * relaxed, acquire fence before s2 — prevents arm64/compiler
         * reordering the final seq check before payload reads. */
        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        unsigned long key = __atomic_load_n(&shim_map[idx].key, __ATOMIC_RELAXED);
        if (key != target)
            continue;
        unsigned long packed = __atomic_load_n(&shim_map[idx].packed, __ATOMIC_RELAXED);
        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        unsigned long s2 = __atomic_load_n(&shim_map[idx].seq, __ATOMIC_ACQUIRE);
        if (s1 != s2)
            continue; /* slot changed hands mid-read: retry elsewhere */
        unsigned long gen = packed >> 32;
        unsigned long tid = packed & 0xffffffffUL;
        if (gen == 0 || tid == 0)
            continue;
        return (long)tid;
    }
    if (shim_main_tid > 0 && pthread_equal(thread, pthread_self()))
        return (long)shim_main_tid;
    return -1;
}

/* Fork child reset: inherited entries name threads that do not
 * exist in the child; clear the whole table and re-register the
 * calling thread under its FRESH child tid. Other inherited handles
 * then resolve unresolved, never a parent tid. The child is
 * single-threaded at atfork time (no concurrent writers/readers in
 * the child yet), so plain atomic stores are race-free here; seq is
 * reset to 0 (even) explicitly, including slots inherited mid-claim
 * (odd in the parent). No locks exist anywhere in this shim, so the
 * child handler can never wait on an inherited lock. Premise: the
 * surviving thread's tid in the child is FRESH (== child pid);
 * registration records SYS_gettid() measured in the child, never a
 * copied parent value. */
static void shim_atfork_child(void)
{
    for (unsigned i = 0; i < SHIM_MAP_SLOTS; i++) {
        __atomic_store_n(&shim_map[i].packed, 0, __ATOMIC_RELAXED);
        __atomic_store_n(&shim_map[i].key, 0, __ATOMIC_RELAXED);
        __atomic_store_n(&shim_map[i].seq, 0, __ATOMIC_RELAXED);
    }
    shim_main_tid = (pid_t)syscall(SYS_gettid);
    {
        pthread_t self = pthread_self();
        unsigned long gen = __atomic_fetch_add(&shim_gen_counter, 1, __ATOMIC_RELAXED);
        unsigned long packed = (gen << 32) | (unsigned long)(unsigned int)shim_main_tid;
        unsigned start = shim_hash(self);
        for (unsigned probe = 0; probe < SHIM_MAP_SLOTS; probe++) {
            unsigned idx = (start + probe) & (SHIM_MAP_SLOTS - 1);
            if (__atomic_load_n(&shim_map[idx].key, __ATOMIC_RELAXED) != 0)
                continue;
            __atomic_fetch_add(&shim_map[idx].seq, 1, __ATOMIC_RELAXED);
            __atomic_store_n(&shim_map[idx].key, (unsigned long)self, __ATOMIC_RELAXED);
            __atomic_store_n(&shim_map[idx].packed, packed, __ATOMIC_RELAXED);
            __atomic_fetch_add(&shim_map[idx].seq, 1, __ATOMIC_RELAXED);
            break;
        }
    }
}

static void shim_resolve(void);

static void shim_resolve(void);

int pthread_create(pthread_t *thread, const pthread_attr_t *attr,
                   void *(*start)(void *), void *arg)
{
    shim_resolve();
    if (!real_pthread_create)
        return ENOSYS;
    struct shim_trampoline *tr = malloc(sizeof(*tr));
    if (!tr)
        return real_pthread_create(thread, attr, start, arg);
    tr->start = start;
    tr->arg = arg;
    return real_pthread_create(thread, attr, shim_thread_trampoline, tr);
}

static volatile int shim_resolving = 0;
static volatile int shim_resolved = 0;

static void shim_resolve(void)
{
    if (shim_resolved || shim_resolving)
        return;
    shim_resolving = 1;
    real_tgkill = (tgkill_fn)dlsym(RTLD_NEXT, "tgkill");
    real_pthread_kill = (pthread_kill_fn)dlsym(RTLD_NEXT, "pthread_kill");
    real_kill_fn = (kill_fn)dlsym(RTLD_NEXT, "kill");
    real_raise_fn = (raise_fn)dlsym(RTLD_NEXT, "raise");
    real_pthread_gettid_np =
        (pthread_gettid_np_fn)dlsym(RTLD_NEXT, "pthread_gettid_np");
    real_pthread_create =
        (pthread_create_fn)dlsym(RTLD_NEXT, "pthread_create");
    shim_main_tid = (pid_t)syscall(SYS_gettid);
    {
        const char *hv = getenv("PGDIAG_HOLD_WRITER_MS");
        if (hv) {
            int v = atoi(hv);
            shim_hold_ms = v > 0 ? v : 0;
        }
    }
    {
        const char *gv = getenv("PGINLINE_DIAG_ABORT_TRACE");
        shim_gate_on = (gv && strcmp(gv, "1") == 0) ? 1 : 0;
    }
    shim_resolved = 1;
    shim_resolving = 0;
}

__attribute__((constructor)) static void shim_init(void)
{
    shim_resolve();
    shim_main_tid = (pid_t)syscall(SYS_gettid);
    shim_map_insert(pthread_self(), shim_main_tid, NULL);
    pthread_atfork(NULL, NULL, shim_atfork_child);
}

static void shim_append_str(char *buf, int *off, const char *s)
{
    while (*s)
        buf[(*off)++] = *s++;
}

static void shim_append_long(char *buf, int *off, long v)
{
    char tmp[24];
    int n = 0;
    unsigned long u;
    if (v < 0) {
        buf[(*off)++] = '-';
        u = (unsigned long)(-(v + 1)) + 1;
    } else {
        u = (unsigned long)v;
    }
    do {
        tmp[n++] = (char)('0' + (u % 10));
        u /= 10;
    } while (u);
    while (n > 0)
        buf[(*off)++] = tmp[--n];
}

static int shim_wanted(int sig)
{
    return sig >= SIGRTMIN && sig <= SIGRTMIN + 2;
}

/* Log-before-forward; preserves errno; single bounded write loop.
 * selkind != NULL adds " sel=<kill-selector-kind>" (kill() only). */
static void shim_log(const char *via, long target_tgid, long target_tid,
                     int sig, const char *tidvia, const char *selkind)
{
    if (!shim_gate_on)
        return; /* env gate off: pure pass-through, zero log output */
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    char buf[384];
    int off = 0;
    shim_append_str(buf, &off, "PGDIAG-SEND pid=");
    shim_append_long(buf, &off, (long)getpid());
    shim_append_str(buf, &off, " sendtid=");
    shim_append_long(buf, &off, (long)syscall(SYS_gettid));
    shim_append_str(buf, &off, " via=");
    shim_append_str(buf, &off, via);
    shim_append_str(buf, &off, " target_tgid=");
    shim_append_long(buf, &off, target_tgid);
    shim_append_str(buf, &off, " target_tid=");
    shim_append_long(buf, &off, target_tid);
    shim_append_str(buf, &off, " tidvia=");
    shim_append_str(buf, &off, tidvia);
    if (selkind) {
        shim_append_str(buf, &off, " sel=");
        shim_append_str(buf, &off, selkind);
    }
    shim_append_str(buf, &off, " sig=");
    shim_append_long(buf, &off, sig);
    shim_append_str(buf, &off, " mono_ns=");
    shim_append_long(buf, &off, (long)(ts.tv_sec * 1000000000L + ts.tv_nsec));
    buf[off++] = '\n';
    int saved_errno = errno;
    ssize_t written = 0;
    while (written < off) {
        ssize_t w = write(2, buf + written, (size_t)(off - written));
        if (w <= 0) break;
        written += w;
    }
    errno = saved_errno;
}

int tgkill(pid_t tgid, pid_t tid, int sig)
{
    shim_resolve();
    if (shim_wanted(sig))
        shim_log("tgkill", (long)tgid, (long)tid, sig, "direct", NULL);
    if (!real_tgkill) {
        errno = ENOSYS;
        return -1;
    }
    return real_tgkill(tgid, tid, sig);
}

int pthread_kill(pthread_t thread, int sig)
{
    shim_resolve();
    if (shim_wanted(sig)) {
        long tid;
        const char *via = "unresolved";
        if (real_pthread_gettid_np) {
            tid = (long)real_pthread_gettid_np(thread);
            via = "gettid_np";
        } else if ((tid = shim_lookup_tid(thread)) > 0) {
            /* Create-map (pthread_create trampoline records exact tid
             * at thread start). Single lookup: the tagged tid is the
             * one snapshot that was validated. */
            via = "create-map";
        } else {
            tid = -1;
        }
        shim_log("pthread_kill", (long)getpid(), tid, sig, via, NULL);
        if (tid < 0 && shim_gate_on) {
            char pbuf[128];
            int poff = 0;
            shim_append_str(pbuf, &poff, "PGDIAG-SEND-PTHREAD pid=");
            shim_append_long(pbuf, &poff, (long)getpid());
            shim_append_str(pbuf, &poff, " pthread=");
            shim_append_long(pbuf, &poff, (long)(unsigned long)thread);
            pbuf[poff++] = '\n';
            ssize_t w = write(2, pbuf, (size_t)poff);
            (void)w;
        }
    }
    if (!real_pthread_kill)
        return ENOSYS;
    return real_pthread_kill(thread, sig);
}

int raise(int sig)
{
    shim_resolve();
    if (shim_wanted(sig))
        shim_log("raise", (long)getpid(), (long)syscall(SYS_gettid), sig, "self", NULL);
    if (!real_raise_fn)
        return -1;
    return real_raise_fn(sig);
}

int kill(pid_t pid, int sig)
{
    shim_resolve();
    if (shim_wanted(sig)) {
        /* kill() selector denotes a process/group, never a receiving
         * TID: log the selector kind explicitly (pid / self-group /
         * group); target_tid mirrors the selector arg for pid>0 only.
         * Unrelated-signal calls are forwarded silently. */
        const char *selkind = pid > 0 ? "pid" : (pid == 0 ? "self-group" : "group");
        shim_log("kill", (long)pid, pid > 0 ? (long)pid : -1, sig, "selector", selkind);
    }
    if (!real_kill_fn)
        return -1;
    return real_kill_fn(pid, sig);
}
