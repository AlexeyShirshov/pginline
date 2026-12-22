/* Request-scoped cooperative interrupt delivery. No process signal or timer
 * is sent; PostgreSQL flags are written ONLY by its owning native worker. */
#include "postgres.h"
#include "miscadmin.h"
#include "pginline.h"
#include "cancel.h"
#include <stdatomic.h>
#ifdef __APPLE__
#include "darwin_signals.h"
#endif

extern void (*pginline_interrupt_hook)(void);
extern bool pginline_command_active;
/* Defined by postgres_bridge.c (S4): in a gated spawn-child lifetime,
 * cancel is a per-connection CancelRequest (pid+secret captured at
 * handshake) sent by the bridge, not the in-process watermark below. */
extern int pginline_spawn_lifetime_active(void);
extern int pginline_spawn_cancel(pginline_session_handle handle);
static _Atomic uint64_t cancelled_id;
static uint64_t worker_id;
static bool delivered;

PGINLINE_API void PGINLINE_CALL pginline_cancel(pginline_session_handle session_handle, uint64_t request_id)
{
    if (!request_id) return;
    /* Gated lifetime (S4): route strictly by handle to that session's
     * own backend (pid+secret snapshot in the bridge pool). Unknown or
     * released handles publish nothing; other sessions are untouched.
     * The request-id watermark does not exist across connections. */
    if (pginline_spawn_lifetime_active()) {
        (void)pginline_spawn_cancel(session_handle);
        return;
    }
    /* No return channel exists to report a rejected handle; publish nothing
     * for a non-default session instead of cancelling the default one. */
    if (session_handle != PGINLINE_DEFAULT_SESSION) return;
    /* Monotonic IDs: a late old callback cannot overwrite a newer cancel. */
    uint64_t current = atomic_load_explicit(&cancelled_id, memory_order_relaxed);
    while (current < request_id &&
           !atomic_compare_exchange_weak_explicit(&cancelled_id, &current, request_id,
                                                memory_order_release, memory_order_relaxed)) {}
}

static void poll_cancel(void)
{
#ifdef __APPLE__
    /* Owner-thread timers must be serviced even for ordinary request ID 0. */
    pginline_darwin_poll_signals();
#endif
    if (!worker_id || delivered || !pginline_command_active ||
        InterruptHoldoffCount || QueryCancelHoldoffCount || CritSectionCount)
        return;
    if (atomic_load_explicit(&cancelled_id, memory_order_acquire) != worker_id)
        return;
    delivered = true;
    QueryCancelPending = true;
    InterruptPending = true;
}

void pginline_cancel_begin(uint64_t request_id)
{
    worker_id = request_id;
    delivered = false;
    pginline_command_active = false;
#ifdef __APPLE__
    pginline_interrupt_hook = poll_cancel;
#else
    pginline_interrupt_hook = request_id ? poll_cancel : NULL;
#endif
}

void pginline_cancel_end(void)
{
#ifdef __APPLE__
    pginline_interrupt_hook = pginline_darwin_poll_signals;
#else
    pginline_interrupt_hook = NULL;
#endif
    pginline_command_active = false;
    /* Never leak a late request's pending cancel into the next exchange. */
    if (delivered) QueryCancelPending = false;
    worker_id = 0;
    delivered = false;
}

void pginline_cancel_reset(void)
{
    /* Managed request IDs restart at 1 for each engine lifetime, so the
     * monotonic cancel watermark must restart with the lifetime; stale
     * interrupt flags must not leak into the next startup. Worker-owned. */
    atomic_store_explicit(&cancelled_id, 0, memory_order_release);
    worker_id = 0;
    delivered = false;
    QueryCancelPending = false;
    InterruptPending = false;
}
