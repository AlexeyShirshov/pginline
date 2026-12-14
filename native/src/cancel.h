#ifndef PGINLINE_CANCEL_H
#define PGINLINE_CANCEL_H
#include <stdint.h>
void pginline_cancel_begin(uint64_t request_id);
void pginline_cancel_end(void);
void pginline_cancel_reset(void);
#endif
