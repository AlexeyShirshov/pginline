#include "pginline.h"
#include <stdlib.h>

uint32_t PGINLINE_CALL pginline_abi_version(void) { return PGINLINE_ABI_VERSION; }
uint32_t PGINLINE_CALL pginline_buffer_size(void) { return (uint32_t)sizeof(pginline_buffer); }
void PGINLINE_CALL pginline_free(void *data) { free(data); }
