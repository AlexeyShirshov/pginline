/* Single-owner private signal and cooperative one-shot timer state. */
#ifndef PGINLINE_DARWIN_SIGNALS_H
#define PGINLINE_DARWIN_SIGNALS_H
#include <stdint.h>
typedef struct {
    uint64_t actions, masks, arms, fires, wakeups, denied;
} pginline_darwin_signal_counts;
int pginline_darwin_signals_begin(void);
int pginline_darwin_signals_end(pginline_darwin_signal_counts *out);
void pginline_darwin_poll_signals(void);
void pginline_darwin_signals_snapshot(pginline_darwin_signal_counts *out);
#endif
