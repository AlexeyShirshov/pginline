#ifndef PGINLINE_WIN_FILES_H
#define PGINLINE_WIN_FILES_H
/* Internal Windows port component, not a public provider ABI. An explicit
 * owner context holds a logical cwd and only the handles/descriptors it owns.
 * Paths are UTF-8 at the boundary, UTF-16 at the Win32 filesystem. */
#include <winsock2.h>
#include <windows.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <wchar.h>

typedef struct pginline_win_files {
    DWORD owner;
    wchar_t *cwd;
    HANDLE *handles;
    size_t handle_count, handle_capacity;
    int *fds;
    size_t fd_count, fd_capacity;
} pginline_win_files;

/* Init accepts an explicit fully qualified drive or UNC directory. Does not
 * read/change process cwd. Returns false with a Win32 last-error on failure. */
bool pginline_win_files_init(pginline_win_files *files, const char *absolute);
bool pginline_win_files_release(pginline_win_files *files);
bool pginline_win_chdir(pginline_win_files *files, const char *path);
char *pginline_win_getcwd(pginline_win_files *files); /* free with free() */
/* Return an allocated absolute extended-length Win32 path. Never resolve a
 * drive-relative or rooted-without-drive path using process-global state. */
wchar_t *pginline_win_path(pginline_win_files *files, const char *path);
/* Normal absolute path, UTF-8, for PostgreSQL's own path bookkeeping. */
char *pginline_win_absolute_utf8(pginline_win_files *files, const char *path);
wchar_t *pginline_win_absolute_wide(pginline_win_files *files, const char *path);
/* The handle opener always rejects a final-component reparse point. */
HANDLE pginline_win_open(pginline_win_files *files, const char *path,
    DWORD access, DWORD share, DWORD creation, bool directory);
bool pginline_win_close(pginline_win_files *files, HANDLE handle);
bool pginline_win_read_at(pginline_win_files *files, HANDLE handle,
    uint64_t offset, void *buffer, size_t count);
bool pginline_win_write_at(pginline_win_files *files, HANDLE handle,
    uint64_t offset, const void *buffer, size_t count);
bool pginline_win_size(pginline_win_files *files, HANDLE handle, uint64_t *size);
bool pginline_win_flush(pginline_win_files *files, HANDLE handle);
/* CRT FD boundary for the future native engine port. Only descriptors
 * opened or duplicated through this scope may be closed by it. */
int pginline_win_open_fd(pginline_win_files *files, const char *path, int flags, int mode);
int pginline_win_dup_fd(pginline_win_files *files, int fd);
bool pginline_win_owns_fd(pginline_win_files *files, int fd);
int pginline_win_close_fd(pginline_win_files *files, int fd);
#endif
