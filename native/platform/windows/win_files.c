#include "win_files.h"
#include <errno.h>
#include <fcntl.h>
#include <io.h>
#include <limits.h>
#include <stdlib.h>
#include <string.h>

/* This layer is not a filesystem sandbox: PostgreSQL can intentionally use
 * absolute paths outside its database. It prevents implicit dependence on
 * process cwd and provides explicit engine ownership. No SetCurrentDirectory,
 * _chdir, _dup2, close-all scan, or process-wide locale changes. */
static bool on_owner(const pginline_win_files *files)
{
    if (!files || files->owner != GetCurrentThreadId()) {
        SetLastError(ERROR_INVALID_ACCESS);
        return false;
    }
    return true;
}

static bool slash(wchar_t c) { return c == L'\\' || c == L'/'; }
static bool letter(wchar_t c)
{
    return (c >= L'A' && c <= L'Z') || (c >= L'a' && c <= L'z');
}
static bool drive_absolute(const wchar_t *p)
{
    return letter(p[0]) && p[1] == L':' && slash(p[2]);
}
static bool unc_absolute(const wchar_t *p)
{
    if (!slash(p[0]) || !slash(p[1]) || p[2] == L'?' || p[2] == L'.')
        return false;
    const wchar_t *server = p + 2;
    const wchar_t *end = server;
    while (*end && !slash(*end)) ++end;
    if (end == server || !*end) return false;
    const wchar_t *share = end + 1;
    end = share;
    while (*end && !slash(*end)) ++end;
    return end != share;
}
static bool absolute(const wchar_t *p) { return drive_absolute(p) || unc_absolute(p); }

static wchar_t *from_utf8(const char *text)
{
    if (!text || !*text) { SetLastError(ERROR_INVALID_NAME); return NULL; }
    int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text, -1, NULL, 0);
    if (n <= 0) return NULL;
    if (n > 32760) { SetLastError(ERROR_FILENAME_EXCED_RANGE); return NULL; }
    wchar_t *p = malloc((size_t)n * sizeof(*p));
    if (!p) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text, -1, p, n)) {
        DWORD error = GetLastError(); free(p); SetLastError(error); return NULL;
    }
    for (int i = 0; i < n; ++i) if (p[i] == L'/') p[i] = L'\\';
    return p;
}

static char *to_utf8(const wchar_t *text)
{
    int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, -1, NULL, 0, NULL, NULL);
    if (n <= 0) return NULL;
    char *result = malloc((size_t)n);
    if (!result) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, -1, result, n, NULL, NULL)) {
        DWORD error = GetLastError(); free(result); SetLastError(error); return NULL;
    }
    return result;
}

static bool valid_chars(const wchar_t *path)
{
    for (size_t i = 0; path[i]; ++i) {
        wchar_t c = path[i];
        if (c < 32 || c == L'*' || c == L'?' || c == L'"' || c == L'<' ||
            c == L'>' || c == L'|' || (c == L':' && !(i == 1 && drive_absolute(path)))) {
            SetLastError(ERROR_INVALID_NAME);
            return false;
        }
    }
    return true;
}

/* Normalize only already-absolute paths. In particular, do not ask an
 * ANSI/CRT path helper to resolve a path relative to the host cwd, or rely
 * on the host process manifest/registry long-path setting. Keep the root
 * and collapse dot components lexically before applying the \\?\ prefix. */
static wchar_t *normalize_absolute(wchar_t *path)
{
    size_t root;
    if (drive_absolute(path)) root = 3;
    else if (unc_absolute(path)) {
        const wchar_t *p = path + 2;
        while (*p && !slash(*p)) ++p;
        ++p;
        while (*p && !slash(*p)) ++p;
        root = (size_t)(p - path);
        if (*p) ++root;
    } else {
        free(path); SetLastError(ERROR_INVALID_NAME); return NULL;
    }
    size_t read = root, write = root;
    while (path[read]) {
        while (slash(path[read])) ++read;
        if (!path[read]) break;
        size_t begin = read;
        while (path[read] && !slash(path[read])) ++read;
        size_t n = read - begin;
        if (n == 1 && path[begin] == L'.') continue;
        if (n == 2 && path[begin] == L'.' && path[begin+1] == L'.') {
            while (write > root && !slash(path[write-1])) --write;
            if (write > root) --write;
            continue;
        }
        /* The extended-length namespace preserves trailing dots/spaces.
         * Reject them instead of silently selecting a different pathname. */
        if (n > 255 || path[begin+n-1] == L'.' || path[begin+n-1] == L' ') {
            free(path); SetLastError(n > 255 ? ERROR_FILENAME_EXCED_RANGE : ERROR_INVALID_NAME);
            return NULL;
        }
        if (write && !slash(path[write-1])) path[write++] = L'\\';
        memmove(path+write,path+begin,n*sizeof(*path));
        write += n;
    }
    path[write] = 0;
    return path;
}

static wchar_t *resolve(pginline_win_files *files, const char *path, bool require_absolute)
{
    if (!on_owner(files)) return NULL;
    wchar_t *input = from_utf8(path);
    if (!input) return NULL;
    if (!valid_chars(input)) { free(input); return NULL; }
    wchar_t *combined = input;
    if (!absolute(input)) {
        /* Reject \relative, C:relative, malformed UNC and device namespaces.
         * The only permitted relative path is relative to the stored cwd. */
        if (require_absolute || !files->cwd || slash(input[0]) ||
            (letter(input[0]) && input[1] == L':')) {
            free(input); SetLastError(ERROR_INVALID_NAME); return NULL;
        }
        size_t a = wcslen(files->cwd), b = wcslen(input);
        if (a + b + 2 > 32760) {
            free(input); SetLastError(ERROR_FILENAME_EXCED_RANGE); return NULL;
        }
        combined = malloc((a + b + 2) * sizeof(*combined));
        if (!combined) { free(input); SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
        memcpy(combined, files->cwd, a * sizeof(*combined));
        combined[a] = L'\\';
        memcpy(combined + a + 1, input, (b + 1) * sizeof(*combined));
        free(input);
    }
    return normalize_absolute(combined);
}

static wchar_t *extended(const wchar_t *path)
{
    const wchar_t *prefix = unc_absolute(path) ? L"\\\\?\\UNC\\" : L"\\\\?\\";
    const wchar_t *tail = unc_absolute(path) ? path + 2 : path;
    size_t a = wcslen(prefix), b = wcslen(tail);
    if (a + b + 1 > 32767) { SetLastError(ERROR_FILENAME_EXCED_RANGE); return NULL; }
    wchar_t *result = malloc((a + b + 1) * sizeof(*result));
    if (!result) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    memcpy(result, prefix, a * sizeof(*result));
    memcpy(result + a, tail, (b + 1) * sizeof(*result));
    return result;
}

wchar_t *pginline_win_path(pginline_win_files *files, const char *path)
{
    wchar_t *full = resolve(files, path, false);
    if (!full) return NULL;
    wchar_t *result = extended(full);
    DWORD error = GetLastError();
    free(full);
    if (!result) SetLastError(error);
    return result;
}

wchar_t *pginline_win_absolute_wide(pginline_win_files *files, const char *path)
{
    return resolve(files, path, false);
}

char *pginline_win_absolute_utf8(pginline_win_files *files, const char *path)
{
    wchar_t *full = resolve(files, path, false);
    if (!full) return NULL;
    char *result = to_utf8(full);
    DWORD error = GetLastError();
    free(full);
    if (!result) SetLastError(error);
    return result;
}

static bool set_directory(pginline_win_files *files, const char *path, bool initial)
{
    wchar_t *full = resolve(files, path, initial);
    if (!full) return false;
    wchar_t *io = extended(full);
    if (!io) { DWORD error = GetLastError(); free(full); SetLastError(error); return false; }
    DWORD attrs = GetFileAttributesW(io);
    DWORD error = GetLastError();
    free(io);
    if (attrs == INVALID_FILE_ATTRIBUTES || !(attrs & FILE_ATTRIBUTE_DIRECTORY) ||
        (attrs & FILE_ATTRIBUTE_REPARSE_POINT)) {
        free(full);
        SetLastError(attrs == INVALID_FILE_ATTRIBUTES ? error : ERROR_DIRECTORY);
        return false;
    }
    free(files->cwd);
    files->cwd = full;
    return true;
}

bool pginline_win_files_init(pginline_win_files *files, const char *absolute_path)
{
    if (!files) { SetLastError(ERROR_INVALID_PARAMETER); return false; }
    memset(files, 0, sizeof(*files));
    files->owner = GetCurrentThreadId();
    if (set_directory(files, absolute_path, true)) return true;
    files->owner = 0;
    return false;
}

bool pginline_win_chdir(pginline_win_files *files, const char *path)
{
    return set_directory(files, path, false);
}

char *pginline_win_getcwd(pginline_win_files *files)
{
    if (!on_owner(files)) return NULL;
    return to_utf8(files->cwd);
}

static bool reserve(void **array, size_t *capacity, size_t used, size_t item_size)
{
    if (used < *capacity) return true;
    size_t next = *capacity ? *capacity * 2 : 16;
    if (next < *capacity || next > SIZE_MAX / item_size) {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY); return false;
    }
    void *p = realloc(*array, next * item_size);
    if (!p) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return false; }
    *array = p;
    *capacity = next;
    return true;
}

static size_t handle_index(pginline_win_files *files, HANDLE handle)
{
    if (!on_owner(files)) return SIZE_MAX;
    for (size_t i = 0; i < files->handle_count; ++i)
        if (files->handles[i] == handle) return i;
    SetLastError(ERROR_INVALID_HANDLE);
    return SIZE_MAX;
}

HANDLE pginline_win_open(pginline_win_files *files, const char *path,
    DWORD access, DWORD share, DWORD creation, bool directory)
{
    if (!on_owner(files)) return INVALID_HANDLE_VALUE;
    if (!reserve((void **)&files->handles, &files->handle_capacity,
                 files->handle_count, sizeof(HANDLE))) return INVALID_HANDLE_VALUE;
    wchar_t *full = pginline_win_path(files, path);
    if (!full) return INVALID_HANDLE_VALUE;
    DWORD flags = FILE_FLAG_OPEN_REPARSE_POINT;
    if (directory) flags |= FILE_FLAG_BACKUP_SEMANTICS;
    HANDLE handle = CreateFileW(full, access, share, NULL, creation, flags, NULL);
    DWORD error = GetLastError();
    free(full);
    if (handle == INVALID_HANDLE_VALUE) { SetLastError(error); return handle; }
    BY_HANDLE_FILE_INFORMATION info;
    BOOL valid = GetFileInformationByHandle(handle, &info);
    error = GetLastError();
    if (!valid || (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
        directory != !!(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
        GetFileType(handle) != FILE_TYPE_DISK) {
        CloseHandle(handle);
        SetLastError(valid ? ERROR_INVALID_DATA : error);
        return INVALID_HANDLE_VALUE;
    }
    files->handles[files->handle_count++] = handle;
    return handle;
}

bool pginline_win_close(pginline_win_files *files, HANDLE handle)
{
    size_t i = handle_index(files, handle);
    if (i == SIZE_MAX || !CloseHandle(handle)) return false;
    files->handles[i] = files->handles[--files->handle_count];
    return true;
}

static bool seek_to(pginline_win_files *files, HANDLE handle, uint64_t offset)
{
    if (handle_index(files, handle) == SIZE_MAX) return false;
    if (offset > INT64_MAX) { SetLastError(ERROR_INVALID_PARAMETER); return false; }
    LARGE_INTEGER position;
    position.QuadPart = (LONGLONG)offset;
    return !!SetFilePointerEx(handle, position, NULL, FILE_BEGIN);
}

bool pginline_win_read_at(pginline_win_files *files, HANDLE handle,
    uint64_t offset, void *buffer, size_t count)
{
    if (!seek_to(files, handle, offset)) return false;
    while (count) {
        DWORD n = 0, chunk = count > 0x7fffffffu ? 0x7fffffffu : (DWORD)count;
        if (!ReadFile(handle, buffer, chunk, &n, NULL)) return false;
        if (!n) { SetLastError(ERROR_HANDLE_EOF); return false; }
        buffer = (char *)buffer + n; count -= n;
    }
    return true;
}

bool pginline_win_write_at(pginline_win_files *files, HANDLE handle,
    uint64_t offset, const void *buffer, size_t count)
{
    if (!seek_to(files, handle, offset)) return false;
    while (count) {
        DWORD n = 0, chunk = count > 0x7fffffffu ? 0x7fffffffu : (DWORD)count;
        if (!WriteFile(handle, buffer, chunk, &n, NULL)) return false;
        if (!n) { SetLastError(ERROR_WRITE_FAULT); return false; }
        buffer = (const char *)buffer + n; count -= n;
    }
    return true;
}

bool pginline_win_size(pginline_win_files *files, HANDLE handle, uint64_t *size)
{
    LARGE_INTEGER n;
    if (handle_index(files, handle) == SIZE_MAX || !GetFileSizeEx(handle, &n)) return false;
    *size = (uint64_t)n.QuadPart;
    return true;
}

bool pginline_win_flush(pginline_win_files *files, HANDLE handle)
{
    return handle_index(files, handle) != SIZE_MAX && !!FlushFileBuffers(handle);
}

static size_t fd_index(pginline_win_files *files, int fd)
{
    if (!on_owner(files)) { errno = EPERM; return SIZE_MAX; }
    for (size_t i = 0; i < files->fd_count; ++i)
        if (files->fds[i] == fd) return i;
    errno = EBADF;
    return SIZE_MAX;
}

bool pginline_win_owns_fd(pginline_win_files *files, int fd)
{
    return fd_index(files, fd) != SIZE_MAX;
}

int pginline_win_open_fd(pginline_win_files *files, const char *path, int flags, int mode)
{
    if (!on_owner(files)) { errno = EPERM; return -1; }
    if (!reserve((void **)&files->fds, &files->fd_capacity, files->fd_count, sizeof(int))) {
        errno = ENOMEM; return -1;
    }
    wchar_t *full = pginline_win_path(files, path);
    if (!full) { errno = EINVAL; return -1; }
    /* This is a testable CRT adapter, not PostgreSQL's pgwin32_open yet.
     * The final engine port must preserve its share/delete/retry semantics. */
    int fd = _wopen(full, flags | _O_NOINHERIT, mode);
    int error = errno;
    free(full);
    if (fd < 0) { errno = error; return -1; }
    files->fds[files->fd_count++] = fd;
    return fd;
}

int pginline_win_dup_fd(pginline_win_files *files, int fd)
{
    if (fd_index(files, fd) == SIZE_MAX) return -1;
    if (!reserve((void **)&files->fds, &files->fd_capacity, files->fd_count, sizeof(int))) {
        errno = ENOMEM; return -1;
    }
    int duplicate = _dup(fd);
    if (duplicate < 0) return -1;
    intptr_t os = _get_osfhandle(duplicate);
    if (os == -1 || !SetHandleInformation((HANDLE)os, HANDLE_FLAG_INHERIT, 0)) {
        _close(duplicate); errno = EIO; return -1;
    }
    files->fds[files->fd_count++] = duplicate;
    return duplicate;
}

int pginline_win_close_fd(pginline_win_files *files, int fd)
{
    size_t i = fd_index(files, fd);
    if (i == SIZE_MAX || _close(fd) != 0) return -1;
    files->fds[i] = files->fds[--files->fd_count];
    return 0;
}

bool pginline_win_files_release(pginline_win_files *files)
{
    if (!on_owner(files)) return false;
    DWORD error = ERROR_SUCCESS;
    for (size_t i = 0; i < files->handle_count; ++i)
        if (!CloseHandle(files->handles[i]) && !error) error = GetLastError();
    for (size_t i = 0; i < files->fd_count; ++i)
        if (_close(files->fds[i]) != 0 && !error) error = ERROR_INVALID_HANDLE;
    free(files->handles); free(files->fds); free(files->cwd);
    memset(files, 0, sizeof(*files));
    if (error) { SetLastError(error); return false; }
    return true;
}
