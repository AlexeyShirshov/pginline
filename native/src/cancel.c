/* Request-scoped cooperative interrupt delivery. No process signal or timer
 * is sent; PostgreSQL flags are written ONLY by its owning native worker. */
#include "postgres.h"
#include "miscadmin.h"
#include "pginline.h"
#include "cancel.h"
#include <stdatomic.h>

extern void (*pginline_interrupt_hook)(void);
extern bool pginline_command_active;
static _Atomic uint64_t cancelled_id;
static uint64_t worker_id;
static bool delivered;

PGINLINE_API void PGINLINE_CALL pginline_cancel(uint64_t request_id)
{
    if (!request_id) return;
    /* Monotonic IDs: a late old callback cannot overwrite a newer cancel. */
    uint64_t current = atomic_load_explicit(&cancelled_id, memory_order_relaxed);
    while (current < request_id &&
           !atomic_compare_exchange_weak_explicit(&cancelled_id, &current, request_id,
                                                memory_order_release, memory_order_relaxed)) {}
}

static void poll_cancel(void)
{
    if (!worker_id || delivered || !pginline_command_active || DoingCommandRead ||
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
    pginline_interrupt_hook = request_id ? poll_cancel : NULL;
}

void pginline_cancel_end(void)
{
    pginline_interrupt_hook = NULL;
    pginline_command_active = false;
    /* Never leak a late request's pending cancel into the next exchange. */
    if (delivered) QueryCancelPending = false;
    worker_id = 0;
    delivered = false;
}
