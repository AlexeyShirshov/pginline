#ifndef PGINLINE_H
#define PGINLINE_H
#include <stddef.h>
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

#define PGINLINE_ABI_VERSION 4u
typedef struct pginline_buffer {
    uint8_t *data;
    size_t length;
} pginline_buffer;

enum pginline_status {
    PGINLINE_OK = 0,
    PGINLINE_INVALID_ARGUMENT = 1,
    PGINLINE_INVALID_STATE = 2,
    PGINLINE_OUT_OF_MEMORY = 3,
    PGINLINE_STARTUP_FAILED = 4,
    PGINLINE_ENGINE_FAILED = 5,
    PGINLINE_ISOLATION_FAILED = 6,
    PGINLINE_RESPONSE_LIMIT = 7,
    PGINLINE_SEED_FAILED = 8
};

PGINLINE_API uint32_t PGINLINE_CALL pginline_abi_version(void);
PGINLINE_API uint32_t PGINLINE_CALL pginline_buffer_size(void);
PGINLINE_API void PGINLINE_CALL pginline_free(void *data);

/* Re-identify a PRIVATE, unpublished copy of the exact bundled clean
 * template, before pginline_open. Never call on an existing user cluster.
 * Updates pg_control CRC, nonce and WAL long page headers; on failure the
 * caller must discard the entire staging copy. Same owned diagnostic ABI. */
PGINLINE_API int32_t PGINLINE_CALL pginline_prepare_seed(const char *staging_dir,
                                                       pginline_buffer *output);

/* Single engine lifetime per process. Engine-enabled builds only.
 * Synchronous serialized operations; engine-owned native worker.
 * NUL-terminated absolute UTF-8 paths, borrowed request bytes for the call.
 * The callee initializes output. Any non-null returned data belongs to the
 * caller and must be released with pginline_free, independently of other
 * calls and engine shutdown. Exchange accepts one Query or a bounded extended
 * sequence ending in Sync (see docs/native-abi.md), and returns wire bytes.
 * SQL ERROR is a normal exchange with ErrorResponse and ReadyForQuery.
 * On nonzero status, output is a UTF-8 diagnostic, possibly empty on OOM.
 * See docs/native-abi.md for supported requests and fatal-path restrictions.
 */
PGINLINE_API int32_t PGINLINE_CALL pginline_open(const char *data_dir,
                                               const char *runtime_dir,
                                               pginline_buffer *output);
PGINLINE_API int32_t PGINLINE_CALL pginline_exchange(const uint8_t *input,
                                                   size_t input_len,
                                                   pginline_buffer *output);
PGINLINE_API int32_t PGINLINE_CALL pginline_close(pginline_buffer *output);

#ifdef __cplusplus
}
#endif
#endif
