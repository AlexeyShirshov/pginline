/* Only the experimental PostgreSQL archive has its external path references
 * renamed to these functions. Host/CLR imports and the original standalone
 * PostgreSQL build tools are untouched. Do not use global IAT patching.
 *
 * We intercept pathname-taking OS/CRT calls below PG's own port layer, so
 * pgwin32_open_handle's share flags, retry logic and open mode remain intact.
 * File handles, CRT descriptors, streams, directory iterators and reviewed
 * kernel handle creators share one registry, including mapped views and
 * virtual reservations. Arbitrary process memory faults remain fatal.
 */
#include "win_files.h"
#include "win_engine_paths.h"
#include <direct.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <io.h>
#include <limits.h>
#include <locale.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/utime.h>

/* Same declaration as PostgreSQL port/win32_port.h. */
extern void _dosmaperr(unsigned long);

static _Thread_local pginline_win_files scope;
static _Thread_local bool active;
static _Thread_local pginline_win_path_counts counts;

/* The CRT descriptor table is shared with the host. A file HANDLE handed
 * to _open_osfhandle is no longer separately owned by the native layer;
 * _fdopen in turn transfers the descriptor to a FILE stream. Keep exactly
 * one cleanup record throughout both transitions. */
typedef enum {
    OWN_FILE, OWN_FD, OWN_STREAM, OWN_DIR, OWN_FIND, OWN_KERNEL, OWN_WSA_EVENT,
    OWN_VIEW, OWN_RESERVATION
} owned_kind;
typedef struct {
    owned_kind kind;
    uintptr_t value;
    int stream_fd;
} owned_file;
static _Thread_local owned_file *resources;
static _Thread_local size_t resource_count, resource_capacity;

/* DIR is opaque at all routed PG call sites. The result uses the actual
 * MinGW struct dirent ABI; the iterator itself is private and wide. */
typedef struct {
    HANDLE search;
    WIN32_FIND_DATAW current;
    struct dirent entry;
    bool first, exhausted;
} scoped_directory;

static int destroy_directory(scoped_directory *dir)
{
    BOOL closed = dir->search == INVALID_HANDLE_VALUE || FindClose(dir->search);
    DWORD error = GetLastError();
    free(dir);
    if (!closed) { SetLastError(error); errno = EIO; return -1; }
    return 0;
}

static size_t resource_index(owned_kind kind, uintptr_t value)
{
    for (size_t i = 0; i < resource_count; ++i)
        if (resources[i].kind == kind && resources[i].value == value) return i;
    return SIZE_MAX;
}

static bool reserve_resource(void)
{
    if (resource_count < resource_capacity) return true;
    size_t capacity = resource_capacity ? resource_capacity * 2 : 64;
    if (capacity < resource_capacity || capacity > SIZE_MAX / sizeof(*resources)) {
        errno = ENOMEM; SetLastError(ERROR_NOT_ENOUGH_MEMORY); return false;
    }
    owned_file *next = realloc(resources, capacity * sizeof(*resources));
    if (!next) { errno = ENOMEM; SetLastError(ERROR_NOT_ENOUGH_MEMORY); return false; }
    resources = next; resource_capacity = capacity;
    return true;
}
static void add_resource(owned_kind kind, uintptr_t value, int fd)
{
    resources[resource_count++] = (owned_file){kind, value, fd};
    ++counts.resources_opened;
    if (kind == OWN_KERNEL || kind == OWN_WSA_EVENT) ++counts.kernel_opened;
    if (kind == OWN_VIEW || kind == OWN_RESERVATION) ++counts.memory_opened;
}
static void retire_resource(size_t index)
{
    if (resources[index].kind == OWN_KERNEL || resources[index].kind == OWN_WSA_EVENT)
        ++counts.kernel_closed;
    if (resources[index].kind == OWN_VIEW || resources[index].kind == OWN_RESERVATION)
        ++counts.memory_closed;
    resources[index] = resources[--resource_count];
    ++counts.resources_closed;
}
static bool reject_resource(void)
{
    ++counts.foreign_rejected;
    errno = EBADF;
    SetLastError(ERROR_INVALID_HANDLE);
    return false;
}
static bool readable_fd(int fd)
{
    if (resource_index(OWN_FD, (uintptr_t)fd) != SIZE_MAX) return true;
    for (size_t i = 0; i < resource_count; ++i)
        if (resources[i].kind == OWN_STREAM && resources[i].stream_fd == fd) return true;
    return false;
}
static bool cleanup_resources(void)
{
    bool ok = true;
    while (resource_count) {
        owned_file r = resources[resource_count - 1];
        bool closed = false;
        switch (r.kind) {
            case OWN_FILE: closed = !!CloseHandle((HANDLE)r.value); break;
            case OWN_FD: closed = _close((int)r.value) == 0; break;
            case OWN_STREAM: closed = fclose((FILE *)r.value) == 0; break;
            case OWN_DIR: closed = destroy_directory((scoped_directory *)r.value) == 0; break;
            case OWN_FIND: closed = !!FindClose((HANDLE)r.value); break;
            case OWN_KERNEL: closed = !!CloseHandle((HANDLE)r.value); break;
            case OWN_WSA_EVENT: closed = !!WSACloseEvent((WSAEVENT)r.value); break;
            case OWN_VIEW: closed = !!UnmapViewOfFile((LPCVOID)r.value); break;
            case OWN_RESERVATION: closed = !!VirtualFree((LPVOID)r.value,0,MEM_RELEASE); break;
        }
        if (!closed) ok = false;
        ++counts.cleanup_closed;
        retire_resource(resource_count - 1);
    }
    free(resources); resources = NULL; resource_capacity = 0;
    if (!ok) SetLastError(ERROR_INVALID_HANDLE);
    return ok;
}


/* The normal PG win32env object calls SetEnvironmentVariable and loads
 * multiple CRTs to update their environment caches. It is excluded only
 * from the private archive; these three PG entry points replace it. */
typedef struct env_entry {
    char *name, *value;
    struct env_entry *next;
} env_entry;
static _Thread_local env_entry *environment;
static _Thread_local char *saved_locale;
static _Thread_local int saved_locale_mode;
static _Thread_local DWORD saved_thread_error_mode;
static _Thread_local UINT saved_process_error_mode;
static _Thread_local unsigned winsock_references;

static bool valid_name(const char *name)
{
    return name && *name && !strchr(name, '=');
}
static char *private_getenv(const char *name)
{
    if (!active || !valid_name(name)) return NULL;
    ++counts.environment_reads;
    for (env_entry *p = environment; p; p = p->next)
        if (!_stricmp(p->name, name)) return p->value;
    return NULL;
}
int pgwin32_setenv(const char *name, const char *value, int overwrite)
{
    if (!active) { errno = EPERM; return -1; }
    if (!valid_name(name) || !value) { errno = EINVAL; return -1; }
    for (env_entry *p = environment; p; p = p->next) {
        if (_stricmp(p->name, name)) continue;
        if (!overwrite) return 0;
        char *copy = _strdup(value);
        if (!copy) { errno = ENOMEM; return -1; }
        free(p->value); p->value = copy; ++counts.environment_writes;
        return 0;
    }
    env_entry *p = calloc(1, sizeof(*p));
    if (!p) { errno = ENOMEM; return -1; }
    p->name = _strdup(name); p->value = _strdup(value);
    if (!p->name || !p->value) {
        free(p->name); free(p->value); free(p); errno = ENOMEM; return -1;
    }
    p->next = environment; environment = p; ++counts.environment_writes;
    return 0;
}
int pgwin32_unsetenv(const char *name)
{
    if (!active) { errno = EPERM; return -1; }
    if (!valid_name(name)) { errno = EINVAL; return -1; }
    env_entry **link = &environment;
    while (*link) {
        env_entry *p = *link;
        if (!_stricmp(p->name, name)) {
            *link = p->next;
            free(p->name); free(p->value); free(p);
            ++counts.environment_writes;
            break;
        }
        link = &p->next;
    }
    return 0;
}
int pgwin32_putenv(const char *assignment)
{
    if (!active) { errno = EPERM; return -1; }
    if (!assignment) { errno = EINVAL; return -1; }
    const char *equals = strchr(assignment, '=');
    if (!equals || equals == assignment) { errno = EINVAL; return -1; }
    size_t n = (size_t)(equals - assignment);
    char *name = malloc(n + 1);
    if (!name) { errno = ENOMEM; return -1; }
    memcpy(name, assignment, n); name[n] = 0;
    int result = equals[1] ? pgwin32_setenv(name, equals + 1, 1) : pgwin32_unsetenv(name);
    free(name);
    return result;
}
bool pginline_win_engine_env_set(const char *name, const char *value)
{
    return pgwin32_setenv(name, value, 1) == 0;
}
static int private_putenv_s(const char *name, const char *value)
{
    if (!value) return EINVAL;
    if (!*value) return pgwin32_unsetenv(name) == 0 ? 0 : errno;
    return pgwin32_setenv(name, value, 1) == 0 ? 0 : errno;
}
static void release_environment(void)
{
    while (environment) {
        env_entry *p = environment; environment = p->next;
        free(p->name); free(p->value); free(p);
    }
}

/* UCRT locale changes are per-thread after enabling this mode. Do not
 * change global locale or restore it with a process-wide setlocale call.
 * PostgreSQL's win32setlocale compatibility routine still performs its
 * normal name validation and mapping on the isolated engine thread. */
static bool begin_locale(void)
{
    const char *current = setlocale(LC_ALL, NULL);
    saved_locale = current ? _strdup(current) : NULL;
    if (!saved_locale) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return false; }
    saved_locale_mode = _configthreadlocale(_ENABLE_PER_THREAD_LOCALE);
    if (saved_locale_mode == -1) {
        free(saved_locale); saved_locale = NULL;
        SetLastError(ERROR_INVALID_PARAMETER); return false;
    }
    if (!setlocale(LC_ALL, "C")) {
        _configthreadlocale(saved_locale_mode);
        free(saved_locale); saved_locale = NULL;
        SetLastError(ERROR_INVALID_PARAMETER); return false;
    }
    return true;
}
static bool end_locale(void)
{
    bool ok = setlocale(LC_ALL, saved_locale) != NULL;
    if (_configthreadlocale(saved_locale_mode) == -1) ok = false;
    free(saved_locale); saved_locale = NULL;
    return ok;
}

bool pginline_win_engine_paths_begin(const char *absolute)
{
    if (active) { SetLastError(ERROR_ALREADY_INITIALIZED); return false; }
    if (!pginline_win_files_init(&scope, absolute)) return false;
    if (!begin_locale()) {
        DWORD error = GetLastError();
        pginline_win_files_release(&scope);
        SetLastError(error); return false;
    }
    memset(&counts, 0, sizeof(counts));
    saved_thread_error_mode = GetThreadErrorMode();
    /* Preserve the host-visible process error mode for the whole
     * lifetime. CRT initialization at DLL load clears
     * SEM_NOGPFAULTERRORBOX process-wide (live CI evidence, issue #91:
     * mode 0x8003 -> 0x8001 during the first engine lifetime, tripping
     * the host-isolation monitor in WindowsSmoke), and the archive's
     * thread-scoped SetErrorMode redirect cannot undo a process-wide
     * change made outside the archive. Re-assert the bit at scope begin
     * and restore the captured process mode at scope end, so neither
     * the lifetime nor disposal changes host-visible state. */
    saved_process_error_mode = GetErrorMode() | SEM_NOGPFAULTERRORBOX;
    SetErrorMode(saved_process_error_mode);
    active = true;
    return true;
}
bool pginline_win_engine_paths_end(pginline_win_path_counts *result)
{
    if (!active || !result) { SetLastError(ERROR_INVALID_PARAMETER); return false; }
    bool resources_ok = cleanup_resources();
    *result = counts;
    active = false;
    bool winsock_ok = true;
    while (winsock_references) {
        if (WSACleanup() != 0) winsock_ok = false;
        --winsock_references;
    }
    bool scope_ok = pginline_win_files_release(&scope);
    release_environment();
    bool locale_ok = end_locale();
    /* Restore the process mode captured (and bit-asserted) at scope
     * begin; see the comment there. Signals-shutdown failure in
     * pginline_worker_release skips this end entirely, but that path
     * already fails the lifetime closed (EIO), so no host-visible
     * guarantee is claimed for it. */
    SetErrorMode(saved_process_error_mode);
    bool error_mode_ok = !!SetThreadErrorMode(saved_thread_error_mode, NULL);
    return resources_ok && scope_ok && locale_ok && error_mode_ok && winsock_ok;
}

static bool relative_path(const char *path)
{
    if (!path || !*path) return false;
    return path[0] != '/' && path[0] != '\\' &&
        !(path[1] == ':');
}
static bool in_scope(const char *path)
{
    if (!active) {
        SetLastError(ERROR_INVALID_ACCESS); errno = EACCES; return false;
    }
    ++counts.resolutions;
    if (relative_path(path)) ++counts.relative_resolutions;
    return true;
}
static wchar_t *wide_path(const char *path)
{
    return in_scope(path) ? pginline_win_path(&scope, path) : NULL;
}
static char *normal_path(const char *path)
{
    return in_scope(path) ? pginline_win_absolute_utf8(&scope, path) : NULL;
}
static void dos_error(void)
{
    DWORD error = GetLastError();
    _dosmaperr(error);
    SetLastError(error);
}
/* Release temporary path buffers without clobbering the actual API status. */
static void release(void *p)
{
    DWORD error = GetLastError();
    int saved = errno;
    free(p);
    errno = saved;
    SetLastError(error);
}

static int scoped_chdir(const char *path)
{
    if (!in_scope(path) || !pginline_win_chdir(&scope, path)) { dos_error(); return -1; }
    ++counts.cwd_changes;
    return 0;
}
static char *scoped_getcwd(char *buffer, int size)
{
    if (!active) { errno = EACCES; return NULL; }
    char *value = pginline_win_getcwd(&scope);
    if (!value) { dos_error(); return NULL; }
    size_t n = strlen(value) + 1;
    if (!buffer) {
        if (size > 0 && n > (size_t)size) {
            free(value); errno = ERANGE; return NULL;
        }
        return value;
    }
    if (size <= 0 || n > (size_t)size) {
        free(value); errno = ERANGE; return NULL;
    }
    memcpy(buffer, value, n);
    free(value);
    return buffer;
}

static HANDLE WINAPI scoped_CreateFileA(LPCSTR name, DWORD access, DWORD share,
    LPSECURITY_ATTRIBUTES attrs, DWORD disposition, DWORD flags, HANDLE template_file)
{
    wchar_t *path = wide_path(name);
    if (!path) return INVALID_HANDLE_VALUE;
    if (!reserve_resource()) { release(path); return INVALID_HANDLE_VALUE; }
    /* Preserve PostgreSQL's sharing/deletion/durability flags. The embedded
     * path must not create an inheritable database file handle. */
    SECURITY_ATTRIBUTES private_attrs;
    if (attrs) {
        private_attrs = *attrs;
        private_attrs.bInheritHandle = FALSE;
        attrs = &private_attrs;
    }
    HANDLE result = CreateFileW(path, access, share, attrs, disposition, flags, template_file);
    release(path);
    if (result != INVALID_HANDLE_VALUE) {
        add_resource(OWN_FILE, (uintptr_t)result, -1);
        ++counts.file_opens;
    }
    return result;
}

static DWORD WINAPI scoped_GetFileAttributesA(LPCSTR name)
{
    wchar_t *path = wide_path(name);
    if (!path) return INVALID_FILE_ATTRIBUTES;
    DWORD result = GetFileAttributesW(path);
    release(path);
    return result;
}
static BOOL WINAPI scoped_GetFileAttributesExA(LPCSTR name, GET_FILEEX_INFO_LEVELS level, LPVOID info)
{
    wchar_t *path = wide_path(name);
    if (!path) return FALSE;
    BOOL result = GetFileAttributesExW(path, level, info);
    release(path);
    return result;
}
static BOOL WINAPI scoped_SetFileAttributesA(LPCSTR name, DWORD attrs)
{
    wchar_t *path = wide_path(name);
    if (!path) return FALSE;
    BOOL result = SetFileAttributesW(path, attrs);
    release(path);
    return result;
}
static BOOL WINAPI scoped_CreateDirectoryA(LPCSTR name, LPSECURITY_ATTRIBUTES attrs)
{
    wchar_t *path = wide_path(name);
    if (!path) return FALSE;
    BOOL result = CreateDirectoryW(path, attrs);
    release(path);
    return result;
}
static BOOL WINAPI scoped_RemoveDirectoryA(LPCSTR name)
{
    wchar_t *path = wide_path(name);
    if (!path) return FALSE;
    BOOL result = RemoveDirectoryW(path);
    release(path);
    return result;
}
static BOOL WINAPI scoped_DeleteFileA(LPCSTR name)
{
    wchar_t *path = wide_path(name);
    if (!path) return FALSE;
    BOOL result = DeleteFileW(path);
    release(path);
    return result;
}
static BOOL WINAPI scoped_MoveFileExA(LPCSTR from, LPCSTR to, DWORD flags)
{
    wchar_t *source = wide_path(from);
    if (!source) return FALSE;
    wchar_t *destination = to ? wide_path(to) : NULL;
    if (to && !destination) { release(source); return FALSE; }
    BOOL result = MoveFileExW(source, destination, flags);
    release(destination); release(source);
    return result;
}
static BOOL WINAPI scoped_MoveFileA(LPCSTR from, LPCSTR to)
{
    return scoped_MoveFileExA(from, to, 0);
}
static BOOL WINAPI scoped_CopyFileA(LPCSTR from, LPCSTR to, BOOL fail_if_exists)
{
    wchar_t *source = wide_path(from);
    if (!source) return FALSE;
    wchar_t *destination = wide_path(to);
    if (!destination) { release(source); return FALSE; }
    BOOL result = CopyFileW(source, destination, fail_if_exists);
    release(destination); release(source);
    return result;
}
static DWORD WINAPI scoped_GetFullPathNameA(LPCSTR name, DWORD size, LPSTR buffer, LPSTR *part)
{
    char *path = normal_path(name);
    if (!path) return 0;
    size_t n = strlen(path);
    if (part) *part = NULL;
    if (!buffer || size <= n) { free(path); return (DWORD)n + 1; }
    memcpy(buffer, path, n + 1);
    if (part) {
        char *last = strrchr(buffer, '\\');
        if (last && last[1]) *part = last + 1;
    }
    free(path);
    return (DWORD)n;
}
/* cleanup_path() only requests short names to invoke shell commands.
 * Those commands are disabled for this embedded archive. Retain the
 * normalized UTF-8 path instead of using the process ANSI codepage. */
static DWORD WINAPI scoped_GetShortPathNameA(LPCSTR name,LPSTR buffer,DWORD size)
{
    char *path = normal_path(name);
    if (!path) return 0;
    size_t n = strlen(path);
    if (!buffer || size <= n) { free(path); return (DWORD)n+1; }
    memcpy(buffer,path,n+1);
    free(path);
    return (DWORD)n;
}
static BOOL WINAPI scoped_SetCurrentDirectoryA(LPCSTR name)
{
    return scoped_chdir(name) == 0;
}
static DWORD WINAPI scoped_GetCurrentDirectoryA(DWORD size, LPSTR buffer)
{
    if (!active) { SetLastError(ERROR_INVALID_ACCESS); return 0; }
    char *path = pginline_win_getcwd(&scope);
    if (!path) return 0;
    size_t n = strlen(path);
    if (!buffer || size <= n) { free(path); return (DWORD)n + 1; }
    memcpy(buffer, path, n + 1);
    free(path);
    return (DWORD)n;
}

/* Allow wildcards only in the last directory search component, not in
 * ordinary file paths. PostgreSQL's Win32 dirent fallback uses dirname\*. */
static wchar_t *search_pattern(const char *name)
{
    if (!name || !*name) { SetLastError(ERROR_INVALID_NAME); return NULL; }
    const char *last = NULL;
    for (const char *p = name; *p; ++p)
        if (*p == '/' || *p == '\\') last = p;
    const char *pattern = last ? last + 1 : name;
    if (!strchr(pattern, '*') && !strchr(pattern, '?')) return wide_path(name);
    size_t dir_len = last ? (size_t)(last - name) : 1;
    if (last && dir_len == 2 && name[1] == ':') ++dir_len;
    if (last && dir_len == 0) { SetLastError(ERROR_INVALID_NAME); return NULL; }
    char *dir = malloc(dir_len + 1);
    if (!dir) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    if (last) memcpy(dir, name, dir_len); else dir[0] = '.';
    dir[dir_len] = 0;
    wchar_t *base = wide_path(dir);
    release(dir);
    if (!base) return NULL;
    int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, pattern, -1, NULL, 0);
    if (length <= 0) { release(base); return NULL; }
    size_t n = wcslen(base);
    if (n + (size_t)length + 1 > 32767) {
        free(base); SetLastError(ERROR_FILENAME_EXCED_RANGE); return NULL;
    }
    wchar_t *full = realloc(base, (n + (size_t)length + 1) * sizeof(*full));
    if (!full) { free(base); SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    if (n && full[n-1] != L'\\') full[n++] = L'\\';
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, pattern, -1, full + n, length)) {
        release(full); return NULL;
    }
    return full;
}

static bool find_result(WIN32_FIND_DATAA *out, const WIN32_FIND_DATAW *in)
{
    memset(out, 0, sizeof(*out));
    out->dwFileAttributes = in->dwFileAttributes;
    out->ftCreationTime = in->ftCreationTime;
    out->ftLastAccessTime = in->ftLastAccessTime;
    out->ftLastWriteTime = in->ftLastWriteTime;
    out->nFileSizeHigh = in->nFileSizeHigh;
    out->nFileSizeLow = in->nFileSizeLow;
    out->dwReserved0 = in->dwReserved0;
    out->dwReserved1 = in->dwReserved1;
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, in->cFileName, -1,
        out->cFileName, (int)sizeof(out->cFileName), NULL, NULL)) return false;
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, in->cAlternateFileName, -1,
        out->cAlternateFileName, (int)sizeof(out->cAlternateFileName), NULL, NULL)) return false;
    return true;
}
static HANDLE WINAPI scoped_FindFirstFileA(LPCSTR name, LPWIN32_FIND_DATAA data)
{
    wchar_t *path = search_pattern(name);
    if (!path) return INVALID_HANDLE_VALUE;
    if (!reserve_resource()) { release(path); return INVALID_HANDLE_VALUE; }
    WIN32_FIND_DATAW wide;
    HANDLE result = FindFirstFileW(path, &wide);
    release(path);
    if (result != INVALID_HANDLE_VALUE && !find_result(data, &wide)) {
        DWORD error = GetLastError();
        FindClose(result); SetLastError(error); return INVALID_HANDLE_VALUE;
    }
    if (result != INVALID_HANDLE_VALUE) {
        add_resource(OWN_FIND, (uintptr_t)result, -1);
        ++counts.directory_opens;
    }
    return result;
}
static BOOL WINAPI scoped_FindNextFileA(HANDLE handle, LPWIN32_FIND_DATAA data)
{
    if (!active || resource_index(OWN_FIND, (uintptr_t)handle) == SIZE_MAX)
        return reject_resource();
    WIN32_FIND_DATAW wide;
    return FindNextFileW(handle, &wide) && find_result(data, &wide);
}

static int scoped_mkdir(const char *name)
{
    return scoped_CreateDirectoryA(name, NULL) ? 0 : (dos_error(), -1);
}
static int scoped_rmdir(const char *name)
{
    return scoped_RemoveDirectoryA(name) ? 0 : (dos_error(), -1);
}
static int scoped_unlink(const char *name)
{
    return scoped_DeleteFileA(name) ? 0 : (dos_error(), -1);
}
static int scoped_rename(const char *from, const char *to)
{
    /* CRT rename does not replace an existing target. PG's pgrename uses
     * MoveFileEx(..., MOVEFILE_REPLACE_EXISTING), intercepted separately. */
    return scoped_MoveFileExA(from, to, 0) ? 0 : (dos_error(), -1);
}
static int scoped_access(const char *name, int mode)
{
    wchar_t *path = wide_path(name);
    if (!path) { dos_error(); return -1; }
    int result = _waccess(path, mode);
    release(path);
    return result;
}
static int scoped_chmod(const char *name, int mode)
{
    wchar_t *path = wide_path(name);
    if (!path) { dos_error(); return -1; }
    int result = _wchmod(path, mode);
    release(path);
    return result;
}
static int scoped_utime(const char *name, struct _utimbuf *times)
{
    wchar_t *path = wide_path(name);
    if (!path) { dos_error(); return -1; }
    int result = _wutime(path, times);
    release(path);
    return result;
}
static FILE *scoped_fopen(const char *name, const char *mode)
{
    wchar_t *path = wide_path(name);
    if (!path) { dos_error(); return NULL; }
    wchar_t wide_mode[32];
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, mode, -1, wide_mode, 32)) {
        release(path); dos_error(); return NULL;
    }
    if (!reserve_resource()) { release(path); return NULL; }
    FILE *result = _wfopen(path, wide_mode);
    release(path);
    if (result) {
        add_resource(OWN_STREAM, (uintptr_t)result, _fileno(result));
        ++counts.file_opens;
    }
    return result;
}
static int scoped_open(const char *name, int flags, int mode)
{
    wchar_t *path = wide_path(name);
    if (!path) { dos_error(); return -1; }
    if (!reserve_resource()) { release(path); return -1; }
    int result = _wopen(path, flags | _O_NOINHERIT, mode);
    release(path);
    if (result >= 0) {
        add_resource(OWN_FD, (uintptr_t)result, -1);
        ++counts.file_opens;
    }
    return result;
}

/* Enumerate with wide Win32 calls on the extended absolute path, rather
 * than passing UTF-8 through the MinGW ANSI dirent implementation. */
static DIR *scoped_opendir(const char *name)
{
    wchar_t *path = wide_path(name);
    if (!path) { dos_error(); return NULL; }
    DWORD attr = GetFileAttributesW(path);
    if (attr == INVALID_FILE_ATTRIBUTES || !(attr & FILE_ATTRIBUTE_DIRECTORY)) {
        DWORD error = attr == INVALID_FILE_ATTRIBUTES ? GetLastError() : ERROR_DIRECTORY;
        free(path); SetLastError(error); dos_error(); return NULL;
    }
    if (!reserve_resource()) { release(path); return NULL; }
    size_t n = wcslen(path);
    wchar_t *pattern = realloc(path,(n+3)*sizeof(*path));
    if (!pattern) { free(path); errno = ENOMEM; return NULL; }
    if (n && pattern[n-1] != L'\\') pattern[n++] = L'\\';
    pattern[n++] = L'*'; pattern[n] = 0;
    scoped_directory *dir = calloc(1,sizeof(*dir));
    if (!dir) { free(pattern); errno = ENOMEM; return NULL; }
    dir->search = FindFirstFileW(pattern,&dir->current);
    DWORD error = GetLastError();
    free(pattern);
    if (dir->search == INVALID_HANDLE_VALUE && error != ERROR_FILE_NOT_FOUND) {
        free(dir); SetLastError(error); dos_error(); return NULL;
    }
    dir->first = dir->search != INVALID_HANDLE_VALUE;
    dir->exhausted = !dir->first;
    add_resource(OWN_DIR,(uintptr_t)dir,-1);
    ++counts.directory_opens;
    errno = 0;
    return (DIR *)dir;
}

static BOOL WINAPI scoped_CloseHandle(HANDLE handle)
{
    if (!active) return reject_resource();
    size_t index = resource_index(OWN_FILE, (uintptr_t)handle);
    if (index == SIZE_MAX) index = resource_index(OWN_KERNEL, (uintptr_t)handle);
    if (index == SIZE_MAX) {
        ++counts.untracked_nonfile_closes;
        return reject_resource();
    }
    BOOL ok = CloseHandle(handle);
    if (ok) retire_resource(index);
    return ok;
}

/* All ordinary kernel handles issued to the archive must have an owner.
 * Never close an arbitrary handle just because GetFileType cannot classify
 * it. Named signal-pipe and process-spawn paths are explicitly denied. */
static LPSECURITY_ATTRIBUTES noninheriting(LPSECURITY_ATTRIBUTES attrs, SECURITY_ATTRIBUTES *copy)
{
    if (!attrs) return NULL;
    *copy = *attrs;
    copy->bInheritHandle = FALSE;
    return copy;
}
static bool kernel_slot(void)
{
    if (!active) return reject_resource();
    return reserve_resource();
}
static HANDLE register_kernel(HANDLE handle)
{
    if (handle && handle != INVALID_HANDLE_VALUE)
        add_resource(OWN_KERNEL, (uintptr_t)handle, -1);
    return handle;
}
static HANDLE WINAPI scoped_CreateEventA(LPSECURITY_ATTRIBUTES attrs, BOOL manual, BOOL initial, LPCSTR name)
{
    if (!kernel_slot()) return NULL;
    SECURITY_ATTRIBUTES copy;
    return register_kernel(CreateEventA(noninheriting(attrs, &copy), manual, initial, name));
}
static HANDLE WINAPI scoped_CreateSemaphoreA(LPSECURITY_ATTRIBUTES attrs, LONG initial, LONG maximum, LPCSTR name)
{
    if (!kernel_slot()) return NULL;
    SECURITY_ATTRIBUTES copy;
    return register_kernel(CreateSemaphoreA(noninheriting(attrs, &copy), initial, maximum, name));
}
/* The pinned Win32 shmem implementation constructs "Global/PostgreSQL:"
 * plus the absolute data path. Kernel object names have their own much
 * shorter length limit, and interpreting UTF-8 as ANSI is incorrect.
 * For that specific PostgreSQL name use the local volume/file identity,
 * so differing path spelling/case for the same directory stays locked to
 * the same short name. This is not a cross-server compatibility promise. */
static bool mapping_name(const char *name,wchar_t *result,size_t capacity)
{
    static const char prefix[] = "Global/PostgreSQL:";
    static const char native_prefix[] = "Global\\PostgreSQL:";
    if (!name) return true;
    if (!strncmp(name,prefix,sizeof(prefix)-1) ||
        !strncmp(name,native_prefix,sizeof(native_prefix)-1)) {
        wchar_t *path = wide_path(name+sizeof(prefix)-1);
        if (!path) return false;
        HANDLE dir = CreateFileW(path,FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,NULL,OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,NULL);
        DWORD error = GetLastError();
        free(path);
        if (dir == INVALID_HANDLE_VALUE) { SetLastError(error); return false; }
        BY_HANDLE_FILE_INFORMATION info;
        BOOL ok = GetFileInformationByHandle(dir,&info);
        error = GetLastError();
        CloseHandle(dir);
        if (!ok) { SetLastError(error); return false; }
        if (!(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) {
            SetLastError(ERROR_DIRECTORY); return false;
        }
        int n = swprintf(result,capacity,L"Local\\PgInline-%08lX-%08lX%08lX",
            (unsigned long)info.dwVolumeSerialNumber,(unsigned long)info.nFileIndexHigh,
            (unsigned long)info.nFileIndexLow);
        if (n < 0 || (size_t)n >= capacity) { SetLastError(ERROR_INSUFFICIENT_BUFFER); return false; }
        return true;
    }
    return MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,name,-1,result,(int)capacity) != 0;
}

static HANDLE WINAPI scoped_CreateFileMappingA(HANDLE file, LPSECURITY_ATTRIBUTES attrs,
    DWORD protection, DWORD hi, DWORD lo, LPCSTR name)
{
    if (file != INVALID_HANDLE_VALUE &&
        resource_index(OWN_FILE, (uintptr_t)file) == SIZE_MAX) {
        reject_resource(); return NULL;
    }
    if (!kernel_slot()) return NULL;
    SECURITY_ATTRIBUTES copy;
    wchar_t mapped[260];
    if (!mapping_name(name,mapped,260)) return NULL;
    SetLastError(ERROR_SUCCESS);
    return register_kernel(CreateFileMappingW(file,noninheriting(attrs,&copy),
        protection,hi,lo,name ? mapped : NULL));
}
static HANDLE WINAPI scoped_OpenFileMappingA(DWORD access, BOOL inherit, LPCSTR name)
{
    (void)inherit;
    if (!kernel_slot()) return NULL;
    wchar_t mapped[260];
    if (!name || !mapping_name(name,mapped,260)) return NULL;
    return register_kernel(OpenFileMappingW(access,FALSE,mapped));
}
/* A mapping HANDLE and a mapped view have separate lifetimes. Closing
 * the former does not unmap the latter. On a contained FATAL the normal
 * PG shmem callbacks may be skipped; the scope still owns both resources. */
static LPVOID WINAPI scoped_MapViewOfFileEx(HANDLE mapping,DWORD access,DWORD hi,
    DWORD lo,SIZE_T bytes,LPVOID address)
{
    if (!active || resource_index(OWN_KERNEL,(uintptr_t)mapping) == SIZE_MAX) {
        reject_resource(); return NULL;
    }
    if (!reserve_resource()) return NULL;
    LPVOID view = MapViewOfFileEx(mapping,access,hi,lo,bytes,address);
    if (view) add_resource(OWN_VIEW,(uintptr_t)view,-1);
    return view;
}
static LPVOID WINAPI scoped_MapViewOfFile(HANDLE mapping,DWORD access,DWORD hi,DWORD lo,SIZE_T bytes)
{
    return scoped_MapViewOfFileEx(mapping,access,hi,lo,bytes,NULL);
}
static BOOL WINAPI scoped_UnmapViewOfFile(LPCVOID address)
{
    size_t index = resource_index(OWN_VIEW,(uintptr_t)address);
    if (!active || index == SIZE_MAX) return reject_resource();
    BOOL ok = UnmapViewOfFile(address);
    if (ok) retire_resource(index);
    return ok;
}

/* The pinned standalone Windows backend reserves a guard region before
 * mapping shared memory. Commit-only operations inside an existing
 * reservation are allowed only within that reservation; the complete
 * allocation is retired once at MEM_RELEASE. Never operate on host pages. */
static bool reservation_contains(LPCVOID address,SIZE_T bytes)
{
    if (!address || !bytes) return false;
    MEMORY_BASIC_INFORMATION info;
    if (!VirtualQuery(address,&info,sizeof(info)) || !info.AllocationBase ||
        resource_index(OWN_RESERVATION,(uintptr_t)info.AllocationBase) == SIZE_MAX)
        return false;
    uintptr_t start = (uintptr_t)address;
    if (bytes > UINTPTR_MAX-start) return false;
    uintptr_t end = start+bytes;
    MEMORY_BASIC_INFORMATION last;
    return VirtualQuery((LPCVOID)(end-1),&last,sizeof(last)) &&
        last.AllocationBase == info.AllocationBase;
}
static LPVOID WINAPI scoped_VirtualAllocEx(HANDLE process,LPVOID address,SIZE_T bytes,DWORD type,DWORD protect)
{
    (void)process;(void)address;(void)bytes;(void)type;(void)protect;
    ++counts.host_state_calls_blocked;
    SetLastError(ERROR_ACCESS_DENIED); errno = EPERM; return NULL;
}
static LPVOID WINAPI scoped_VirtualAlloc(LPVOID address,SIZE_T bytes,DWORD type,DWORD protect)
{
    if (!active || !bytes) { reject_resource(); return NULL; }
    if (type & MEM_RESERVE) {
        if (!reserve_resource()) return NULL;
        LPVOID result = VirtualAlloc(address,bytes,type,protect);
        if (result) add_resource(OWN_RESERVATION,(uintptr_t)result,-1);
        return result;
    }
    if (type != MEM_COMMIT || !reservation_contains(address,bytes)) {
        reject_resource(); return NULL;
    }
    return VirtualAlloc(address,bytes,type,protect);
}
static BOOL WINAPI scoped_VirtualFree(LPVOID address,SIZE_T bytes,DWORD type)
{
    if (!active) return reject_resource();
    if (type == MEM_RELEASE && !bytes) {
        size_t index = resource_index(OWN_RESERVATION,(uintptr_t)address);
        if (index == SIZE_MAX) return reject_resource();
        BOOL ok = VirtualFree(address,0,MEM_RELEASE);
        if (ok) retire_resource(index);
        return ok;
    }
    if (type != MEM_DECOMMIT || !reservation_contains(address,bytes))
        return reject_resource();
    return VirtualFree(address,bytes,type);
}

static HANDLE WINAPI scoped_OpenProcess(DWORD access, BOOL inherit, DWORD pid)
{
    (void)inherit;
    /* Process inspection/liveness only. No termination, remote memory or
     * duplicate-handle rights for a foreign process in the embedded path. */
    const DWORD allowed = SYNCHRONIZE | PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION;
    if (access & ~allowed) { SetLastError(ERROR_ACCESS_DENIED); return NULL; }
    if (!kernel_slot()) return NULL;
    return register_kernel(OpenProcess(access, FALSE, pid));
}
static BOOL WINAPI scoped_OpenProcessToken(HANDLE process, DWORD access, PHANDLE out)
{
    /* Read-only access; never modify the host's process token. */
    if (!out || (access & ~(TOKEN_QUERY | TOKEN_QUERY_SOURCE))) {
        SetLastError(ERROR_ACCESS_DENIED); return FALSE;
    }
    if (!kernel_slot()) return FALSE;
    if (!OpenProcessToken(process, access, out)) return FALSE;
    register_kernel(*out);
    return TRUE;
}
static BOOL WINAPI scoped_DuplicateHandle(HANDLE source_process, HANDLE source, HANDLE target_process,
    LPHANDLE target, DWORD access, BOOL inherit, DWORD options)
{
    (void)inherit;
    HANDLE self = GetCurrentProcess();
    size_t index = resource_index(OWN_KERNEL, (uintptr_t)source);
    owned_kind kind = OWN_KERNEL;
    if (index == SIZE_MAX) {
        index = resource_index(OWN_FILE, (uintptr_t)source);
        kind = OWN_FILE;
    }
    if (!active || source_process != self || target_process != self ||
        !target || index == SIZE_MAX || (options & DUPLICATE_CLOSE_SOURCE)) {
        reject_resource(); return FALSE;
    }
    if (!reserve_resource()) return FALSE;
    if (!DuplicateHandle(self, source, self, target, access, FALSE, options)) return FALSE;
    add_resource(kind, (uintptr_t)*target, -1);
    return TRUE;
}
static HANDLE WINAPI scoped_CreateIoCompletionPort(HANDLE file, HANDLE existing, ULONG_PTR key, DWORD threads)
{
    if (!active ||
        (existing && resource_index(OWN_KERNEL, (uintptr_t)existing) == SIZE_MAX) ||
        (file != INVALID_HANDLE_VALUE && resource_index(OWN_FILE, (uintptr_t)file) == SIZE_MAX)) {
        reject_resource(); return NULL;
    }
    if (!existing && !reserve_resource()) return NULL;
    HANDLE result = CreateIoCompletionPort(file, existing, key, threads);
    return existing ? result : register_kernel(result);
}
static WSAEVENT WSAAPI scoped_WSACreateEvent(void)
{
    if (!kernel_slot()) return WSA_INVALID_EVENT;
    WSAEVENT event = WSACreateEvent();
    if (event != WSA_INVALID_EVENT) add_resource(OWN_WSA_EVENT, (uintptr_t)event, -1);
    return event;
}
static BOOL WSAAPI scoped_WSACloseEvent(WSAEVENT event)
{
    size_t index = resource_index(OWN_WSA_EVENT, (uintptr_t)event);
    if (!active || index == SIZE_MAX) return reject_resource();
    BOOL result = WSACloseEvent(event);
    if (result) retire_resource(index);
    return result;
}

static void denied_global(void)
{
    ++counts.host_state_calls_blocked;
    SetLastError(ERROR_ACCESS_DENIED);
    errno = EPERM;
}
static BOOL WINAPI scoped_CreateProcessA(LPCSTR app, LPSTR command, LPSECURITY_ATTRIBUTES process,
    LPSECURITY_ATTRIBUTES thread, BOOL inherit, DWORD flags, LPVOID env, LPCSTR dir,
    LPSTARTUPINFOA startup, LPPROCESS_INFORMATION info)
{
    (void)app;(void)command;(void)process;(void)thread;(void)inherit;
    (void)flags;(void)env;(void)dir;(void)startup;(void)info;
    denied_global(); return FALSE;
}
static HANDLE WINAPI scoped_CreateNamedPipeA(LPCSTR name,DWORD access,DWORD mode,DWORD instances,
    DWORD out_size,DWORD in_size,DWORD timeout,LPSECURITY_ATTRIBUTES attrs)
{
    (void)name;(void)access;(void)mode;(void)instances;(void)out_size;(void)in_size;(void)timeout;(void)attrs;
    denied_global(); return INVALID_HANDLE_VALUE;
}
static BOOL WINAPI scoped_CreatePipe(PHANDLE read_pipe,PHANDLE write_pipe,LPSECURITY_ATTRIBUTES attrs,DWORD size)
{
    (void)read_pipe;(void)write_pipe;(void)attrs;(void)size;
    denied_global(); return FALSE;
}
static HANDLE WINAPI scoped_CreateThread(LPSECURITY_ATTRIBUTES attrs,SIZE_T stack,LPTHREAD_START_ROUTINE entry,
    LPVOID argument,DWORD flags,LPDWORD id)
{
    (void)attrs;(void)stack;(void)entry;(void)argument;(void)flags;(void)id;
    denied_global(); return NULL;
}
static BOOL WINAPI scoped_TerminateProcess(HANDLE process,UINT code)
{
    (void)process;(void)code;
    denied_global(); return FALSE;
}
/* Server startup assumptions that cannot be applied to a library host.
 * SetErrorMode can be represented by Windows' thread-local alternative.
 * No application exception or console control handler is ever installed. */
static UINT WINAPI scoped_SetErrorMode(UINT mode)
{
    DWORD previous = GetThreadErrorMode();
    if (!SetThreadErrorMode(mode, NULL)) denied_global();
    return (UINT)previous;
}
static LPTOP_LEVEL_EXCEPTION_FILTER WINAPI scoped_SetUnhandledExceptionFilter(LPTOP_LEVEL_EXCEPTION_FILTER handler)
{
    (void)handler;
    ++counts.host_state_calls_blocked;
    return NULL;
}
static BOOL WINAPI scoped_SetConsoleCtrlHandler(PHANDLER_ROUTINE handler,BOOL add)
{
    (void)handler;(void)add;
    denied_global(); return FALSE;
}
static _Thread_local int private_error_mode;
static int scoped_set_error_mode(int mode)
{
    int previous = private_error_mode;
    if (mode != _REPORT_ERRMODE) private_error_mode = mode;
    ++counts.host_state_calls_blocked;
    return previous;
}
static _Thread_local int private_umask;
static int scoped_umask(int mask)
{
    int previous = private_umask;
    private_umask = mask;
    ++counts.host_state_calls_blocked;
    return previous;
}
static int scoped_setvbuf(FILE *file,char *buffer,int mode,size_t size)
{
    if (resource_index(OWN_STREAM, (uintptr_t)file) != SIZE_MAX)
        return setvbuf(file,buffer,mode,size);
    if (file == stdin || file == stdout || file == stderr) {
        ++counts.host_state_calls_blocked;
        return 0; /* host buffering deliberately unchanged */
    }
    reject_resource(); return -1;
}
static int scoped_setmode(int fd,int mode)
{
    if (readable_fd(fd)) return _setmode(fd,mode);
    if (fd >= 0 && fd <= 2) {
        ++counts.host_state_calls_blocked;
        return _O_BINARY; /* no caller CRT mode mutation */
    }
    reject_resource(); return -1;
}
static int scoped_fflush(FILE *file)
{
    if (!file || file == stdin || file == stdout || file == stderr) {
        ++counts.host_state_calls_blocked; return 0;
    }
    if (resource_index(OWN_STREAM,(uintptr_t)file) == SIZE_MAX) {
        reject_resource(); return EOF;
    }
    return fflush(file);
}
static int scoped_system(const char *command)
{
    (void)command;
    denied_global(); return -1;
}
static FILE *scoped_popen(const char *command, const char *mode)
{
    (void)command; (void)mode;
    denied_global(); return NULL;
}
static int scoped_pclose(FILE *file)
{
    (void)file;
    denied_global(); return -1;
}
static FILE *scoped_freopen(const char *path,const char *mode,FILE *file)
{
    /* No host stream rebinding, even on failure. The reviewed embedded
     * SQL path does not require rebinding any stream. */
    (void)path;(void)mode;(void)file;
    denied_global(); return NULL;
}

static BOOL WINAPI scoped_FindClose(HANDLE handle)
{
    size_t index = resource_index(OWN_FIND, (uintptr_t)handle);
    if (!active || index == SIZE_MAX) return reject_resource();
    BOOL result = FindClose(handle);
    if (result) retire_resource(index);
    return result;
}
static int scoped_open_osfhandle(intptr_t handle, int flags)
{
    size_t index = resource_index(OWN_FILE, (uintptr_t)handle);
    if (!active || index == SIZE_MAX) { reject_resource(); return -1; }
    int fd = _open_osfhandle(handle, flags | _O_NOINHERIT);
    if (fd >= 0) {
        resources[index] = (owned_file){OWN_FD, (uintptr_t)fd, -1};
        ++counts.handle_to_fd;
    }
    return fd;
}
static int scoped_close(int fd)
{
    size_t index = resource_index(OWN_FD, (uintptr_t)fd);
    if (!active || index == SIZE_MAX) { reject_resource(); return -1; }
    int result = _close(fd);
    if (result == 0) retire_resource(index);
    return result;
}
static int scoped_dup(int fd)
{
    /* The real PG descriptor-capacity probe duplicates stderr. It must
     * own only the duplicate, never the caller's original descriptor. */
    if (!active || (!readable_fd(fd) && (fd < 0 || fd > 2))) {
        reject_resource(); return -1;
    }
    if (!reserve_resource()) return -1;
    int result = _dup(fd);
    if (result < 0) return -1;
    intptr_t handle = _get_osfhandle(result);
    if (handle == -1 || !SetHandleInformation((HANDLE)handle, HANDLE_FLAG_INHERIT, 0)) {
        _close(result); errno = EIO; return -1;
    }
    add_resource(OWN_FD, (uintptr_t)result, -1);
    return result;
}
static FILE *scoped_fdopen(int fd, const char *mode)
{
    size_t index = resource_index(OWN_FD, (uintptr_t)fd);
    if (!active || index == SIZE_MAX) { reject_resource(); return NULL; }
    FILE *stream = _fdopen(fd, mode);
    if (stream) {
        resources[index] = (owned_file){OWN_STREAM, (uintptr_t)stream, fd};
        ++counts.fd_to_stream;
    }
    return stream;
}
static int scoped_fclose(FILE *stream)
{
    size_t index = resource_index(OWN_STREAM, (uintptr_t)stream);
    if (!active || index == SIZE_MAX) { reject_resource(); return EOF; }
    int result = fclose(stream);
    /* fclose consumes the stream even if flushing the buffer reports EOF. */
    retire_resource(index);
    return result;
}
static struct dirent *scoped_readdir(DIR *dir)
{
    if (!active || resource_index(OWN_DIR, (uintptr_t)dir) == SIZE_MAX) {
        reject_resource(); return NULL;
    }
    scoped_directory *own = (scoped_directory *)dir;
    if (own->exhausted) { errno = 0; return NULL; }
    if (!own->first && !FindNextFileW(own->search,&own->current)) {
        DWORD error = GetLastError();
        own->exhausted = true;
        if (error == ERROR_NO_MORE_FILES) errno = 0;
        else { SetLastError(error); dos_error(); }
        return NULL;
    }
    own->first = false;
    memset(&own->entry,0,sizeof(own->entry));
    int n = WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,
        own->current.cFileName,-1,own->entry.d_name,(int)sizeof(own->entry.d_name),NULL,NULL);
    if (!n) {
        /* MinGW's public dirent ABI has a bounded UTF-8 name field.
         * Do not truncate or substitute a name. */
        errno = GetLastError() == ERROR_INSUFFICIENT_BUFFER ? ENAMETOOLONG : EILSEQ;
        return NULL;
    }
    own->entry.d_namlen = (unsigned short)(n-1);
    errno = 0;
    return &own->entry;
}
static int scoped_closedir(DIR *dir)
{
    size_t index = resource_index(OWN_DIR, (uintptr_t)dir);
    if (!active || index == SIZE_MAX) { reject_resource(); return -1; }
    int result = destroy_directory((scoped_directory *)dir);
    retire_resource(index);
    return result;
}

/* Each real symbol and PE import-address slot has its own replacement name.
 * objcopy only renames references inside the private archive; these actual
 * native calls remain untouched. No process-wide hook or fallback cwd. */
#define REDIRECT(ret, call, name, target, params, args) \
    ret call pginline_redirect_##name params { return target args; } \
    __typeof__(&pginline_redirect_##name) pginline_redirect___imp_##name = &pginline_redirect_##name

REDIRECT(int, __cdecl, chdir, scoped_chdir, (const char *p), (p));
REDIRECT(int, __cdecl, _chdir, scoped_chdir, (const char *p), (p));
REDIRECT(char *, __cdecl, getcwd, scoped_getcwd, (char *p, int n), (p,n));
REDIRECT(char *, __cdecl, _getcwd, scoped_getcwd, (char *p, int n), (p,n));
REDIRECT(int, __cdecl, mkdir, scoped_mkdir, (const char *p), (p));
REDIRECT(int, __cdecl, _mkdir, scoped_mkdir, (const char *p), (p));
REDIRECT(int, __cdecl, rmdir, scoped_rmdir, (const char *p), (p));
REDIRECT(int, __cdecl, _rmdir, scoped_rmdir, (const char *p), (p));
REDIRECT(int, __cdecl, unlink, scoped_unlink, (const char *p), (p));
REDIRECT(int, __cdecl, _unlink, scoped_unlink, (const char *p), (p));
REDIRECT(int, __cdecl, remove, scoped_unlink, (const char *p), (p));
REDIRECT(int, __cdecl, rename, scoped_rename, (const char *a, const char *b), (a,b));
REDIRECT(int, __cdecl, access, scoped_access, (const char *p, int mode), (p,mode));
REDIRECT(int, __cdecl, _access, scoped_access, (const char *p, int mode), (p,mode));
REDIRECT(int, __cdecl, chmod, scoped_chmod, (const char *p, int mode), (p,mode));
REDIRECT(int, __cdecl, _chmod, scoped_chmod, (const char *p, int mode), (p,mode));
REDIRECT(int, __cdecl, _utime, scoped_utime, (const char *p, struct _utimbuf *t), (p,t));
REDIRECT(FILE *, __cdecl, fopen, scoped_fopen, (const char *p, const char *m), (p,m));
REDIRECT(DIR *, __cdecl, opendir, scoped_opendir, (const char *p), (p));
REDIRECT(HANDLE, WINAPI, CreateFileA, scoped_CreateFileA,
    (LPCSTR p,DWORD a,DWORD s,LPSECURITY_ATTRIBUTES sa,DWORD d,DWORD f,HANDLE t),(p,a,s,sa,d,f,t));
REDIRECT(DWORD, WINAPI, GetFileAttributesA, scoped_GetFileAttributesA,(LPCSTR p),(p));
REDIRECT(BOOL, WINAPI, GetFileAttributesExA, scoped_GetFileAttributesExA,
    (LPCSTR p,GET_FILEEX_INFO_LEVELS l,LPVOID i),(p,l,i));
REDIRECT(BOOL, WINAPI, SetFileAttributesA, scoped_SetFileAttributesA,(LPCSTR p,DWORD a),(p,a));
REDIRECT(BOOL, WINAPI, CreateDirectoryA, scoped_CreateDirectoryA,(LPCSTR p,LPSECURITY_ATTRIBUTES a),(p,a));
REDIRECT(BOOL, WINAPI, RemoveDirectoryA, scoped_RemoveDirectoryA,(LPCSTR p),(p));
REDIRECT(BOOL, WINAPI, DeleteFileA, scoped_DeleteFileA,(LPCSTR p),(p));
REDIRECT(BOOL, WINAPI, MoveFileExA, scoped_MoveFileExA,(LPCSTR a,LPCSTR b,DWORD f),(a,b,f));
REDIRECT(BOOL, WINAPI, MoveFileA, scoped_MoveFileA,(LPCSTR a,LPCSTR b),(a,b));
REDIRECT(BOOL, WINAPI, CopyFileA, scoped_CopyFileA,(LPCSTR a,LPCSTR b,BOOL f),(a,b,f));
REDIRECT(DWORD, WINAPI, GetFullPathNameA, scoped_GetFullPathNameA,(LPCSTR p,DWORD n,LPSTR b,LPSTR *f),(p,n,b,f));
REDIRECT(DWORD, WINAPI, GetShortPathNameA, scoped_GetShortPathNameA,(LPCSTR p,LPSTR b,DWORD n),(p,b,n));
REDIRECT(BOOL, WINAPI, SetCurrentDirectoryA, scoped_SetCurrentDirectoryA,(LPCSTR p),(p));
REDIRECT(DWORD, WINAPI, GetCurrentDirectoryA, scoped_GetCurrentDirectoryA,(DWORD n,LPSTR p),(n,p));
REDIRECT(HANDLE, WINAPI, FindFirstFileA, scoped_FindFirstFileA,(LPCSTR p,LPWIN32_FIND_DATAA d),(p,d));
REDIRECT(BOOL, WINAPI, FindNextFileA, scoped_FindNextFileA,(HANDLE h,LPWIN32_FIND_DATAA d),(h,d));

#define OPEN_REDIRECT(name) \
    int __cdecl pginline_redirect_##name(const char *p, int flags, ...) { \
        int mode = 0; \
        if (flags & _O_CREAT) { va_list args; va_start(args,flags); mode = va_arg(args,int); va_end(args); } \
        return scoped_open(p,flags,mode); \
    } \
    __typeof__(&pginline_redirect_##name) pginline_redirect___imp_##name = &pginline_redirect_##name

OPEN_REDIRECT(open);
OPEN_REDIRECT(_open);

REDIRECT(BOOL, WINAPI, CloseHandle, scoped_CloseHandle, (HANDLE h), (h));
REDIRECT(BOOL, WINAPI, FindClose, scoped_FindClose, (HANDLE h), (h));
REDIRECT(int, __cdecl, _open_osfhandle, scoped_open_osfhandle, (intptr_t h,int f), (h,f));
REDIRECT(int, __cdecl, close, scoped_close, (int f), (f));
REDIRECT(int, __cdecl, _close, scoped_close, (int f), (f));
REDIRECT(int, __cdecl, dup, scoped_dup, (int f), (f));
REDIRECT(int, __cdecl, _dup, scoped_dup, (int f), (f));
REDIRECT(FILE *, __cdecl, fdopen, scoped_fdopen, (int f,const char *m), (f,m));
REDIRECT(FILE *, __cdecl, _fdopen, scoped_fdopen, (int f,const char *m), (f,m));
REDIRECT(int, __cdecl, fclose, scoped_fclose, (FILE *f), (f));
REDIRECT(struct dirent *, __cdecl, readdir, scoped_readdir, (DIR *d), (d));
REDIRECT(int, __cdecl, closedir, scoped_closedir, (DIR *d), (d));


REDIRECT(char *, __cdecl, getenv, private_getenv, (const char *n), (n));
REDIRECT(int, __cdecl, putenv, pgwin32_putenv, (const char *a), (a));
REDIRECT(int, __cdecl, _putenv, pgwin32_putenv, (const char *a), (a));
REDIRECT(int, __cdecl, setenv, pgwin32_setenv, (const char *n,const char *v,int o), (n,v,o));
REDIRECT(int, __cdecl, unsetenv, pgwin32_unsetenv, (const char *n), (n));
REDIRECT(int, __cdecl, _putenv_s, private_putenv_s, (const char *n,const char *v), (n,v));

REDIRECT(HANDLE, WINAPI, CreateEventA, scoped_CreateEventA,(LPSECURITY_ATTRIBUTES a,BOOL m,BOOL i,LPCSTR n),(a,m,i,n));
REDIRECT(HANDLE, WINAPI, CreateSemaphoreA, scoped_CreateSemaphoreA,(LPSECURITY_ATTRIBUTES a,LONG i,LONG m,LPCSTR n),(a,i,m,n));
REDIRECT(HANDLE, WINAPI, CreateFileMappingA, scoped_CreateFileMappingA,(HANDLE h,LPSECURITY_ATTRIBUTES a,DWORD p,DWORD hi,DWORD lo,LPCSTR n),(h,a,p,hi,lo,n));
REDIRECT(HANDLE, WINAPI, OpenFileMappingA, scoped_OpenFileMappingA,(DWORD a,BOOL i,LPCSTR n),(a,i,n));
REDIRECT(LPVOID, WINAPI, MapViewOfFile, scoped_MapViewOfFile,(HANDLE h,DWORD a,DWORD hi,DWORD lo,SIZE_T n),(h,a,hi,lo,n));
REDIRECT(LPVOID, WINAPI, MapViewOfFileEx, scoped_MapViewOfFileEx,(HANDLE h,DWORD a,DWORD hi,DWORD lo,SIZE_T n,LPVOID p),(h,a,hi,lo,n,p));
REDIRECT(BOOL, WINAPI, UnmapViewOfFile, scoped_UnmapViewOfFile,(LPCVOID p),(p));
REDIRECT(LPVOID, WINAPI, VirtualAlloc, scoped_VirtualAlloc,(LPVOID p,SIZE_T n,DWORD t,DWORD f),(p,n,t,f));
REDIRECT(LPVOID, WINAPI, VirtualAllocEx, scoped_VirtualAllocEx,(HANDLE h,LPVOID p,SIZE_T n,DWORD t,DWORD f),(h,p,n,t,f));
REDIRECT(BOOL, WINAPI, VirtualFree, scoped_VirtualFree,(LPVOID p,SIZE_T n,DWORD t),(p,n,t));
REDIRECT(HANDLE, WINAPI, OpenProcess, scoped_OpenProcess,(DWORD a,BOOL i,DWORD p),(a,i,p));
REDIRECT(BOOL, WINAPI, OpenProcessToken, scoped_OpenProcessToken,(HANDLE h,DWORD a,PHANDLE p),(h,a,p));
REDIRECT(BOOL, WINAPI, DuplicateHandle, scoped_DuplicateHandle,(HANDLE p,HANDLE h,HANDLE q,LPHANDLE t,DWORD a,BOOL i,DWORD o),(p,h,q,t,a,i,o));
REDIRECT(HANDLE, WINAPI, CreateIoCompletionPort, scoped_CreateIoCompletionPort,(HANDLE f,HANDLE p,ULONG_PTR k,DWORD t),(f,p,k,t));
REDIRECT(WSAEVENT, WSAAPI, WSACreateEvent, scoped_WSACreateEvent,(void),());
REDIRECT(BOOL, WSAAPI, WSACloseEvent, scoped_WSACloseEvent,(WSAEVENT e),(e));
REDIRECT(BOOL, WINAPI, CreateProcessA, scoped_CreateProcessA,(LPCSTR a,LPSTR b,LPSECURITY_ATTRIBUTES c,LPSECURITY_ATTRIBUTES d,BOOL e,DWORD f,LPVOID g,LPCSTR h,LPSTARTUPINFOA i,LPPROCESS_INFORMATION j),(a,b,c,d,e,f,g,h,i,j));
REDIRECT(HANDLE, WINAPI, CreateNamedPipeA, scoped_CreateNamedPipeA,(LPCSTR n,DWORD a,DWORD m,DWORD i,DWORD o,DWORD b,DWORD t,LPSECURITY_ATTRIBUTES s),(n,a,m,i,o,b,t,s));
REDIRECT(BOOL, WINAPI, CreatePipe, scoped_CreatePipe,(PHANDLE a,PHANDLE b,LPSECURITY_ATTRIBUTES c,DWORD d),(a,b,c,d));
REDIRECT(HANDLE, WINAPI, CreateThread, scoped_CreateThread,(LPSECURITY_ATTRIBUTES a,SIZE_T b,LPTHREAD_START_ROUTINE c,LPVOID d,DWORD e,LPDWORD f),(a,b,c,d,e,f));
REDIRECT(BOOL, WINAPI, TerminateProcess, scoped_TerminateProcess,(HANDLE h,UINT c),(h,c));
REDIRECT(UINT, WINAPI, SetErrorMode, scoped_SetErrorMode,(UINT m),(m));
REDIRECT(LPTOP_LEVEL_EXCEPTION_FILTER, WINAPI, SetUnhandledExceptionFilter, scoped_SetUnhandledExceptionFilter,(LPTOP_LEVEL_EXCEPTION_FILTER h),(h));
REDIRECT(BOOL, WINAPI, SetConsoleCtrlHandler, scoped_SetConsoleCtrlHandler,(PHANDLER_ROUTINE h,BOOL a),(h,a));
REDIRECT(int, __cdecl, _set_error_mode, scoped_set_error_mode,(int m),(m));
REDIRECT(int, __cdecl, umask, scoped_umask,(int m),(m));
REDIRECT(int, __cdecl, _umask, scoped_umask,(int m),(m));
REDIRECT(int, __cdecl, setvbuf, scoped_setvbuf,(FILE *f,char *b,int m,size_t s),(f,b,m,s));
REDIRECT(int, __cdecl, _setmode, scoped_setmode,(int f,int m),(f,m));
REDIRECT(int, __cdecl, fflush, scoped_fflush,(FILE *f),(f));
REDIRECT(FILE *, __cdecl, freopen, scoped_freopen,(const char *p,const char *m,FILE *f),(p,m,f));

REDIRECT(int, __cdecl, system, scoped_system, (const char *p), (p));
REDIRECT(FILE *, __cdecl, _popen, scoped_popen, (const char *p,const char *m), (p,m));
REDIRECT(int, __cdecl, _pclose, scoped_pclose, (FILE *f), (f));

static int scoped_WSAStartup(WORD version,LPWSADATA data)
{
    if (!active) return WSASYSNOTREADY;
    int rc = WSAStartup(version,data);
    if (!rc) ++winsock_references;
    return rc;
}
static int scoped_WSACleanup(void)
{
    if (!active || !winsock_references) {
        WSASetLastError(WSANOTINITIALISED); return SOCKET_ERROR;
    }
    int rc = WSACleanup();
    if (!rc) --winsock_references;
    return rc;
}
REDIRECT(int, WSAAPI, WSAStartup, scoped_WSAStartup,(WORD v,LPWSADATA d),(v,d));
REDIRECT(int, WSAAPI, WSACleanup, scoped_WSACleanup,(void),());
