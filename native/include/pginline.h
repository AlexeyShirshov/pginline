#ifndef PGINLINE_H
#define PGINLINE_H

#include <stdint.h>

#if defined(_WIN32)
# if defined(PGINLINE_BUILD)
#  define PGINLINE_API __declspec(dllexport)
# else
#  define PGINLINE_API __declspec(dllimport)
# endif
# define PGINLINE_CALL __cdecl
#else
# define PGINLINE_API __attribute__((visibility("default")))
# define PGINLINE_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

PGINLINE_API uint32_t PGINLINE_CALL pginline_abi_version(void);

/* Experimental single-engine ABI (available in engine-enabled builds only).
 * The result bytes are borrowed until the next call or close.
 * All engine calls must use the same OS thread.
 */
#include <stddef.h>
PGINLINE_API int PGINLINE_CALL pginline_open(const char *data_dir, const char *runtime_dir);
PGINLINE_API int PGINLINE_CALL pginline_exchange(const uint8_t *input, size_t input_len,
                                                const uint8_t **output, size_t *output_len);
PGINLINE_API int PGINLINE_CALL pginline_close(void);

#ifdef __cplusplus
}
#endif

#endif
