/* Windows exports for the common PgInline ABI. Reuse the checked seed
 * implementation; the Unix directory-fsync primitive has no equivalent
 * general Windows contract and must never claim success. */
#include "pginline.h"
#include "seed_windows.h"
#include <windows.h>
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

PGINLINE_API int32_t PGINLINE_CALL pginline_prepare_seed(const char *path,pginline_buffer *out)
{
    if (!out) return PGINLINE_INVALID_ARGUMENT;
    *out = (pginline_buffer){0};
    if (!path || !*path) return PGINLINE_INVALID_ARGUMENT;
    const char *stage = NULL;
    if (pginline_win_prepare_seed(path,&stage)) return PGINLINE_OK;
    DWORD error = GetLastError();
    char message[512];
    int n = snprintf(message,sizeof(message),"Cannot %s (Win32 error %lu)",
                     stage ? stage : "prepare PostgreSQL seed",(unsigned long)error);
    if (n > 0) {
        size_t length = (size_t)n < sizeof(message) ? (size_t)n : sizeof(message)-1;
        out->data = malloc(length);
        if (out->data) {
            memcpy(out->data,message,length);
            out->length = length;
        }
    }
    return PGINLINE_SEED_FAILED;
}
PGINLINE_API int32_t PGINLINE_CALL pginline_sync_directory(const char *path)
{
    (void)path;
    return ENOTSUP;
}
