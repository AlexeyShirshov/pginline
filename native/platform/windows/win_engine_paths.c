/* Only the experimental PostgreSQL archive has its external path references
 * renamed to these functions. Host/CLR imports and the original standalone
 * PostgreSQL build tools are untouched. Do not use global IAT patching.
 *
 * We intercept pathname-taking OS/CRT calls below PG's own port layer, so
 * pgwin32_open_handle's share flags, retry logic and open mode remain intact.
 * File handles, CRT descriptors, FILE streams and directory iterators are
 * tracked with explicit ownership transfers. Other kernel handles remain
 * under review; no consumer DLL is produced.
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
    OWN_FILE, OWN_FD, OWN_STREAM, OWN_DIR, OWN_FIND
} owned_kind;
typedef struct {
    owned_kind kind;
    uintptr_t value;
    int stream_fd;
} owned_file;
static _Thread_local owned_file *resources;
static _Thread_local size_t resource_count, resource_capacity;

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
}
static void retire_resource(size_t index)
{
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
            case OWN_DIR: closed = closedir((DIR *)r.value) == 0; break;
            case OWN_FIND: closed = !!FindClose((HANDLE)r.value); break;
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
    active = true;
    return true;
}
bool pginline_win_engine_paths_end(pginline_win_path_counts *result)
{
    if (!active || !result) { SetLastError(ERROR_INVALID_PARAMETER); return false; }
    bool resources_ok = cleanup_resources();
    *result = counts;
    active = false;
    bool scope_ok = pginline_win_files_release(&scope);
    release_environment();
    bool locale_ok = end_locale();
    return resources_ok && scope_ok && locale_ok;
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

/* The MinGW CRT's narrow DIR layout is used by the compiled PG archive.
 * Preserve it in this increment. Convert the absolute path losslessly to
 * the active codepage; reject rather than silently open another path. Full
 * Unicode directory enumeration is a separate port requirement. */
static DIR *scoped_opendir(const char *name)
{
    /* MinGW's narrow dirent layer may internally append a search pattern
     * and canonicalize its argument. Give it a normal absolute path. */
    wchar_t *path = in_scope(name) ? pginline_win_absolute_wide(&scope, name) : NULL;
    if (!path) { dos_error(); return NULL; }
    BOOL substituted = FALSE;
    UINT cp = GetACP();
    DWORD flags = cp == CP_UTF8 ? WC_ERR_INVALID_CHARS : WC_NO_BEST_FIT_CHARS;
    LPBOOL used = cp == CP_UTF8 ? NULL : &substituted;
    int n = WideCharToMultiByte(cp, flags, path, -1, NULL, 0, NULL, used);
    if (n <= 0 || substituted) { free(path); errno = EILSEQ; return NULL; }
    char *native = malloc((size_t)n);
    if (!native) { free(path); errno = ENOMEM; return NULL; }
    if (!WideCharToMultiByte(cp, flags, path, -1, native, n, NULL, used) || substituted) {
        free(native); free(path); errno = EILSEQ; return NULL;
    }
    free(path);
    if (!reserve_resource()) { release(native); return NULL; }
    DIR *result = opendir(native);
    release(native);
    if (result) {
        add_resource(OWN_DIR, (uintptr_t)result, -1);
        ++counts.directory_opens;
    }
    return result;
}


static BOOL WINAPI scoped_CloseHandle(HANDLE handle)
{
    size_t index = resource_index(OWN_FILE, (uintptr_t)handle);
    if (!active) return reject_resource();
    if (index != SIZE_MAX) {
        BOOL ok = CloseHandle(handle);
        if (ok) retire_resource(index);
        return ok;
    }
    /* Other PG kernel objects (events, process handles, shared-memory
     * mappings) are not yet tracked by this increment. Deny unowned
     * file-like objects, count the still-unreviewed nonfile boundary.
     * Never claim this passthrough is complete handle isolation. */
    DWORD previous = GetLastError();
    SetLastError(ERROR_SUCCESS);
    DWORD type = GetFileType(handle);
    DWORD error = GetLastError();
    if (type != FILE_TYPE_UNKNOWN || error == ERROR_SUCCESS)
        return reject_resource();
    SetLastError(previous);
    ++counts.untracked_nonfile_closes;
    return CloseHandle(handle);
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
    return readdir(dir);
}
static int scoped_closedir(DIR *dir)
{
    size_t index = resource_index(OWN_DIR, (uintptr_t)dir);
    if (!active || index == SIZE_MAX) { reject_resource(); return -1; }
    int result = closedir(dir);
    /* MinGW closedir releases its DIR storage even if the OS close fails. */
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
