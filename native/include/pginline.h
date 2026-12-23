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

#define PGINLINE_ABI_VERSION 9u

/* Internal session handle (#88 S2 handle plumbing; S3/S4 gated child
 * construction). PGINLINE_DEFAULT_SESSION (0) is the default session of
 * the current lifetime. In the gated Linux lifetime
 * (PGINLINE_SPAWN_CHILD_PROTOTYPE=1) a nonzero handle routes to its own
 * pooled connection on the supervised child postmaster; outside that
 * lifetime (gate off, or non-Linux) every handle-bearing entry point
 * validates the handle and rejects a nonzero handle with
 * PGINLINE_INVALID_ARGUMENT (pginline_cancel, whose return type is
 * void, silently publishes nothing for a nonzero handle). A nonzero
 * handle never falls back to the default session. */
typedef uint64_t pginline_session_handle;
#define PGINLINE_DEFAULT_SESSION ((pginline_session_handle)0)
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
/* Sync a directory using target libc's real O_DIRECTORY/O_CLOEXEC values.
 * Returns zero or the positive errno, before any engine worker is started. */
PGINLINE_API int32_t PGINLINE_CALL pginline_sync_directory(const char *path);
PGINLINE_API int32_t PGINLINE_CALL pginline_prepare_seed(const char *staging_dir,
                                                       pginline_buffer *output);

/* At most one active engine lifetime per process; after deterministic
 * clean disposal completes, a further lifetime may start with a
 * different data directory (see docs/native-abi.md). Reopening the
 * same data directory within the same process is outside this
 * guarantee. Engine-enabled builds only.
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
PGINLINE_API int32_t PGINLINE_CALL pginline_open(pginline_session_handle session_handle,
                                                const char *data_dir,
                                               const char *runtime_dir,
                                               pginline_buffer *output);
PGINLINE_API int32_t PGINLINE_CALL pginline_exchange(pginline_session_handle session_handle,
                                                    const uint8_t *input,
                                                   size_t input_len,
                                                   pginline_buffer *output);
/* Controlled exchanges use a monotonically increasing, nonzero request ID.
 * Cancel is lock-free and may be called before/during that exact request;
 * it is cooperative, not proof that SQL did not commit. ID 0 disables it.
 * A stream callback runs synchronously on the interop calling thread, borrows bytes
 * only during invocation, and must not reenter PgInline or throw/unwind.
 * Return 0 after consuming (or deliberately discarding) bytes; nonzero
 * poisons the lifetime. A bounded native ring isolates the engine worker.
 * Successful streaming returns ReadyForQuery status
 * separately and has no whole-result buffer. Diagnostic ownership is unchanged. */
typedef int32_t (PGINLINE_CALL *pginline_write_callback)(void *context,
                                                        const uint8_t *bytes, size_t length);
PGINLINE_API int32_t PGINLINE_CALL pginline_exchange_controlled(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t input_len, uint64_t request_id, pginline_buffer *output);
/* One extended-protocol batch member. Native parsing rejects transaction
 * control and COPY before execution. Otherwise identical to controlled exchange. */
PGINLINE_API int32_t PGINLINE_CALL pginline_exchange_batch(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t input_len, uint64_t request_id, pginline_buffer *output);
PGINLINE_API int32_t PGINLINE_CALL pginline_exchange_stream(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t input_len, uint64_t request_id,
    pginline_write_callback writer, void *context, uint8_t *ready, pginline_buffer *output);
/* COPY uses one validated simple query, direction 1=FROM STDIN, 2=TO STDOUT.
 * Reader yields payload bytes (1..capacity), 0=CopyDone, negative=CopyFail.
 * Optional binary target OIDs are checked before source read; type_count=-1
 * accepts the SQL-selected format, otherwise requires binary.
 * Both callbacks execute on the interop caller and must not reenter.
 * Writer receives wire stream in bounded chunks (not just CopyData).
 * Input and output pointers are borrowed until the synchronous call returns. */
typedef int32_t (PGINLINE_CALL *pginline_read_callback)(void *context, uint8_t *bytes, size_t capacity);
PGINLINE_API int32_t PGINLINE_CALL pginline_copy(
    pginline_session_handle session_handle,
    const uint8_t *input, size_t input_len, uint64_t request_id, int32_t direction,
    const uint32_t *types, int32_t type_count, pginline_read_callback reader,
    pginline_write_callback writer, void *context, uint8_t *ready, pginline_buffer *output);
PGINLINE_API void PGINLINE_CALL pginline_cancel(pginline_session_handle session_handle, uint64_t request_id);
PGINLINE_API int32_t PGINLINE_CALL pginline_close(pginline_session_handle session_handle, pginline_buffer *output);

#ifdef __cplusplus
}
#endif
#endif
