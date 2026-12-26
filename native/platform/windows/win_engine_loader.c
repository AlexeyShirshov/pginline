/* The experimental Windows provider exposes the statically linked reviewed
 * PL/pgSQL and pgvector extensions. Never fall back to LoadLibrary for a SQL
 * LOAD request or an arbitrary C function. The registry uses the same
 * embedded backend globals, not an external PostgreSQL executable.
 *
 * Step C (issue #91) staged consumer acceptance, Windows analogue of the
 * Linux step-A / macOS step-B rule: the bridge records the cluster data and
 * runtime directories at engine open. A loader call for any module other
 * than the exact bundled locators is allowed only when the canonical file
 * lies directly inside the canonical runtime lib/postgresql directory and
 * `lib/postgresql/<name>` is present in the managed tracking record
 * .pginline-consumer-extensions.json in that data directory (the file name
 * must match ConsumerExtensionStaging.TrackingFileName on the managed
 * side). Managed staging hash-verifies the bytes before and after
 * placement; native checks canonical path + tracking membership. A
 * same-user writer who can replace a staged file can equally rewrite the
 * tracking record and cluster config in the same directories, so the hash
 * is not re-verified here; loaded code is never sandboxed. Anything else —
 * a manually placed pkglib file, an unstaged absolute path, a $libdir load
 * with no staging for this data directory — is rejected before the real
 * LoadLibraryW.
 *
 * Provenance: an accepted staged LoadLibraryW handle is recorded in the
 * map below. dlsym serves a staged handle only through GetProcAddress on
 * that originating handle, so the OS loader itself bounds lookup to
 * symbols the accepted module exports; no allowlist expansion and no
 * global (NULL-handle) lookup is opened. Bundled handles keep the previous
 * registry rules exactly. Note the step-C symbol audit: the provider DLL
 * currently exports only the 13 ABI symbols, so a consumer module that
 * references backend symbols fails closed at LoadLibraryW import
 * resolution until a future bounded export/ABI gate; this loader policy
 * does not change that exported surface (ABI 8 preserved). */
#include "win_engine_loader.h"
#include "postgres.h"
#include "miscadmin.h"
#include <errno.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>
#include <windows.h>

extern void *pgl_ext_dlopen(const char *file);
extern void *pgl_ext_dlsym(void *handle,const char *symbol);
extern int pgl_ext_dlclose(void *handle);

/* The pinned PL/pgSQL objects were compiled as a PostgreSQL DLL module.
 * CHECK_FOR_INTERRUPTS therefore references a PE import slot for the new
 * embedded interrupt hook. Bind that slot to the actual backend's function
 * pointer variable, as upstream does for the other imported PG globals.
 * Do not copy the hook value: cancel_begin/end change it for each request. */
extern void (*pginline_interrupt_hook)(void);
void (**__imp_pginline_interrupt_hook)(void) = &pginline_interrupt_hook;
static char error_text[256];
static char vector_handle;
extern void *pginline_vector_symbol(const char *name);

/* Staged-identity state. Engine calls run on the one worker thread (the
 * bridge roots call, the worker isolate/release pair and every archive
 * loader call share it), so plain statics match the Linux/macOS roots. */
static char *staged_data_dir;
static char *staged_runtime_dir;
typedef struct { void *handle; unsigned refs; } staged_entry;
static staged_entry staged_handles[16];

static char *copy_string(const char *text)
{
    size_t length = strlen(text) + 1;
    char *copy = malloc(length);
    if (copy) memcpy(copy, text, length);
    return copy;
}

int pginline_win_loader_set_staged_roots(const char *data_dir, const char *runtime_dir)
{
    if (!data_dir || !*data_dir || !runtime_dir || !*runtime_dir) { errno = EINVAL; return -1; }
    char *data_copy = copy_string(data_dir);
    char *runtime_copy = copy_string(runtime_dir);
    if (!data_copy || !runtime_copy) {
        free(data_copy); free(runtime_copy);
        if (!errno) errno = ENOMEM;
        return -1;
    }
    free(staged_data_dir); free(staged_runtime_dir);
    staged_data_dir = data_copy; staged_runtime_dir = runtime_copy;
    return 0;
}

void pginline_win_loader_clear_staged(void)
{
    /* Forget staged provenance and balance any LoadLibraryW calls the
     * backend did not dlclose before shutdown completed (a clean shutdown
     * leaves refs at zero, so this is normally a no-op for handles). The
     * Windows loader refcount is explicit, unlike the macOS dyld image
     * retained across lifetimes; a later staged LoadLibraryW reloads. */
    for (size_t i = 0; i < sizeof(staged_handles)/sizeof(staged_handles[0]); ++i) {
        while (staged_handles[i].refs) {
            FreeLibrary((HMODULE)staged_handles[i].handle);
            --staged_handles[i].refs;
        }
        staged_handles[i].handle = NULL;
    }
    free(staged_data_dir); staged_data_dir = NULL;
    free(staged_runtime_dir); staged_runtime_dir = NULL;
}

static wchar_t *utf8_to_wide(const char *text)
{
    int needed = MultiByteToWideChar(CP_UTF8, 0, text, -1, NULL, 0);
    if (needed <= 0) return NULL;
    wchar_t *wide = malloc((size_t)needed * sizeof(*wide));
    if (!wide) return NULL;
    if (MultiByteToWideChar(CP_UTF8, 0, text, -1, wide, needed) != needed) {
        free(wide);
        return NULL;
    }
    return wide;
}

static char *wide_to_utf8(const wchar_t *wide)
{
    int needed = WideCharToMultiByte(CP_UTF8, 0, wide, -1, NULL, 0, NULL, NULL);
    if (needed <= 0) return NULL;
    char *text = malloc((size_t)needed);
    if (!text) return NULL;
    if (WideCharToMultiByte(CP_UTF8, 0, wide, -1, text, needed, NULL, NULL) != needed) {
        free(text);
        return NULL;
    }
    return text;
}

/* GetFullPathNameW normalization (absolute, `.`/`..`/separator spelling)
 * followed by GetLongPathNameW when the path exists, so the result is the
 * canonical on-disk spelling; a nonexistent path keeps the normalized
 * spelling and the caller decides existence separately. */
static wchar_t *canonical_wide(const wchar_t *path)
{
    DWORD needed = GetFullPathNameW(path, 0, NULL, NULL);
    if (!needed) return NULL;
    wchar_t *full = malloc((size_t)needed * sizeof(*full));
    if (!full) return NULL;
    if (GetFullPathNameW(path, needed, full, NULL) != needed - 1) {
        free(full);
        return NULL;
    }
    DWORD long_needed = GetLongPathNameW(full, NULL, 0);
    if (!long_needed) return full;
    wchar_t *long_path = malloc((size_t)long_needed * sizeof(*long_path));
    if (!long_path) return full;
    if (GetLongPathNameW(full, long_path, long_needed) != long_needed - 1) {
        free(long_path);
        return full;
    }
    free(full);
    return long_path;
}

static wchar_t *existing_canonical(const wchar_t *path)
{
    wchar_t *canonical = canonical_wide(path);
    if (!canonical) return NULL;
    DWORD attributes = GetFileAttributesW(canonical);
    if (attributes == INVALID_FILE_ATTRIBUTES ||
        (attributes & FILE_ATTRIBUTE_DIRECTORY)) {
        free(canonical);
        return NULL;
    }
    return canonical;
}

static int has_dll_suffix(const wchar_t *path)
{
    size_t length = wcslen(path);
    return length >= 4 && !_wcsicmp(path + length - 4, L".dll");
}

static wchar_t *with_dll_suffix(const wchar_t *path)
{
    size_t length = wcslen(path) + 5;
    wchar_t *suffixed = malloc(length * sizeof(*suffixed));
    if (!suffixed) return NULL;
    _snwprintf(suffixed, length, L"%s.dll", path);
    return suffixed;
}

static wchar_t *canonical_candidate(const wchar_t *path)
{
    wchar_t *canonical = existing_canonical(path);
    if (canonical || has_dll_suffix(path)) return canonical;
    /* PostgreSQL appends the loadable suffix in dfmgr before dlopen; retry
     * the suffixed name defensively. A missing file still fails closed,
     * and identity is judged on the resolved file either way. */
    wchar_t *suffixed = with_dll_suffix(path);
    if (!suffixed) return NULL;
    canonical = existing_canonical(suffixed);
    free(suffixed);
    return canonical;
}

/* Canonical runtime lib/postgresql directory for the recorded runtime
 * root, or NULL when it does not resolve to a directory. */
static wchar_t *canonical_pkglib(void)
{
    static const char suffix[] = "/lib/postgresql";
    size_t length = strlen(staged_runtime_dir) + strlen(suffix) + 1;
    char *pkglib = malloc(length);
    if (!pkglib) return NULL;
    snprintf(pkglib, length, "%s%s", staged_runtime_dir, suffix);
    wchar_t *wide = utf8_to_wide(pkglib);
    free(pkglib);
    if (!wide) return NULL;
    wchar_t *canonical = canonical_wide(wide);
    free(wide);
    if (!canonical) return NULL;
    DWORD attributes = GetFileAttributesW(canonical);
    if (attributes == INVALID_FILE_ATTRIBUTES ||
        !(attributes & FILE_ATTRIBUTE_DIRECTORY)) {
        free(canonical);
        return NULL;
    }
    return canonical;
}

/* Targeted scan of the managed tracking record (fixed schema-1 shape,
 * written atomically; paths are validated plain relative paths with no
 * escapes). Missing, oversized or malformed records fail closed. Mirrors
 * the Linux step-A / macOS step-B readers. The record is opened through
 * the wide API because the roots are UTF-8 managed paths. */
static int tracking_lists(const char *relative)
{
    if (!staged_data_dir || !relative) return 0;
    static const wchar_t name[] = L"/.pginline-consumer-extensions.json";
    wchar_t *data_wide = utf8_to_wide(staged_data_dir);
    if (!data_wide) return 0;
    size_t length = wcslen(data_wide) + wcslen(name) + 1;
    wchar_t *path = malloc(length * sizeof(*path));
    if (!path) { free(data_wide); return 0; }
    _snwprintf(path, length, L"%s%s", data_wide, name);
    free(data_wide);
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL,
                              OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    free(path);
    if (file == INVALID_HANDLE_VALUE) return 0;
    LARGE_INTEGER size;
    if (!GetFileSizeEx(file, &size) || size.QuadPart < 0 ||
        size.QuadPart > 256 * 1024) { CloseHandle(file); return 0; }
    char *text = malloc((size_t)size.QuadPart + 1);
    if (!text) { CloseHandle(file); return 0; }
    DWORD got = 0;
    BOOL ok = ReadFile(file, text, (DWORD)size.QuadPart, &got, NULL);
    CloseHandle(file);
    if (!ok || got != (DWORD)size.QuadPart) { free(text); return 0; }
    text[got] = 0;
    int found = 0;
    const char *cursor = text;
    while ((cursor = strstr(cursor, "\"path\"")) != NULL) {
        cursor += strlen("\"path\"");
        while (*cursor == ' ' || *cursor == '\t' || *cursor == '\n' ||
               *cursor == '\r' || *cursor == ':') ++cursor;
        if (*cursor != '"') break; /* malformed after a path key: fail closed */
        ++cursor;
        const char *start = cursor;
        while (*cursor && *cursor != '"' && *cursor != '\\') ++cursor;
        if (*cursor != '"') break;
        size_t entry_length = (size_t)(cursor - start);
        if (entry_length == strlen(relative) &&
            !strncmp(start, relative, entry_length)) { found = 1; break; }
        ++cursor;
    }
    free(text);
    return found;
}

/* Returns the malloc'd canonical wide path to LoadLibraryW when `file` is
 * a staged consumer library for the active data directory, or NULL (fail
 * closed). The file must lie directly inside canonical pkglib. */
static wchar_t *staged_canonical(const char *file)
{
    if (!staged_data_dir || !staged_runtime_dir || !file || !*file) return NULL;
    wchar_t *wide_file = utf8_to_wide(file);
    if (!wide_file) return NULL;
    wchar_t *canonical = canonical_candidate(wide_file);
    if (!canonical && !strchr(file, '/') && !strchr(file, '\\')) {
        /* Bare names reach dlopen already expanded by PostgreSQL against
         * the pkglib search path; attribute them there. */
        static const char suffix[] = "/lib/postgresql/";
        size_t length = strlen(staged_runtime_dir) + strlen(suffix) +
                        strlen(file) + 1;
        char *candidate = malloc(length);
        if (!candidate) { free(wide_file); return NULL; }
        snprintf(candidate, length, "%s%s%s", staged_runtime_dir, suffix, file);
        wchar_t *wide_candidate = utf8_to_wide(candidate);
        free(candidate);
        if (wide_candidate) {
            canonical = canonical_candidate(wide_candidate);
            free(wide_candidate);
        }
    }
    free(wide_file);
    if (!canonical) return NULL;
    wchar_t *pkglib = canonical_pkglib();
    int allowed = 0;
    if (pkglib) {
        const wchar_t *slash = canonical + wcslen(canonical);
        while (slash > canonical && slash[-1] != '/' && slash[-1] != '\\')
            --slash;
        if (slash > canonical &&
            (size_t)(slash - canonical - 1) == wcslen(pkglib) &&
            !_wcsnicmp(canonical, pkglib, wcslen(pkglib))) {
            const wchar_t *base = slash + 1;
            if (_wcsicmp(base, L"plpgsql") && _wcsicmp(base, L"plpgsql.dll") &&
                _wcsicmp(base, L"vector") && _wcsicmp(base, L"vector.dll")) {
                char *base_text = wide_to_utf8(base);
                if (base_text) {
                    size_t relative_length =
                        strlen("lib/postgresql/") + strlen(base_text) + 1;
                    char *relative = malloc(relative_length);
                    if (relative) {
                        snprintf(relative, relative_length,
                                 "lib/postgresql/%s", base_text);
                        allowed = tracking_lists(relative);
                        free(relative);
                    }
                    free(base_text);
                }
            }
        }
        free(pkglib);
    }
    if (!allowed) { free(canonical); return NULL; }
    return canonical;
}

static staged_entry *staged_find(void *handle)
{
    if (!handle) return NULL;
    for (size_t i = 0; i < sizeof(staged_handles)/sizeof(staged_handles[0]); ++i)
        if (staged_handles[i].refs && staged_handles[i].handle == handle)
            return &staged_handles[i];
    return NULL;
}

static int staged_register(void *handle)
{
    staged_entry *entry = staged_find(handle);
    if (entry) { ++entry->refs; return 0; }
    for (size_t i = 0; i < sizeof(staged_handles)/sizeof(staged_handles[0]); ++i) {
        if (!staged_handles[i].refs) {
            staged_handles[i].handle = handle;
            staged_handles[i].refs = 1;
            return 0;
        }
    }
    return -1;
}

char *dlerror(void) { return error_text[0] ? error_text : NULL; }

/* Preserve the caller-visible process error mode across a real OS load.
 * Upstream win32dlopen (removed from the private archive) sets an
 * absolute SEM_FAILCRITICALERRORS|SEM_NOOPENFILEERRORBOX (0x8001)
 * around LoadLibrary and restores the previous mode afterwards, which
 * transiently clears the caller's SEM_NOGPFAULTERRORBOX bit; a load
 * performed here without any dance instead exposes CRT-init-at-load
 * clearing of that bit process-wide until the isolation scope ends.
 * Capture the caller mode, add only the popup-suppression bits for the
 * duration of the load (never clear a caller bit), and restore the
 * captured mode exactly. */
static UINT load_error_mode_begin(void)
{
    UINT previous = GetErrorMode();
    SetErrorMode(previous | SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX);
    return previous;
}
static void load_error_mode_end(UINT previous)
{
    SetErrorMode(previous);
}

void *dlopen(const char *file,int mode)
{
    (void)mode;
    if (!file) {
        snprintf(error_text,sizeof(error_text),"PgInline Windows: extension is not in the reviewed static registry");
        return NULL;
    }
    const char *base = file;
    for (const char *p = file; *p; ++p)
        if (*p == '/' || *p == '\\') base = p+1;
    /* PostgreSQL resolves $libdir/vector through a real, hashed metadata
     * file called 'vector' (no executable DLL). Accept only that canonical
     * spelling in this runtime; aliases must not cause a second _PG_init. */
    size_t length = strlen(pkglib_path);
    if (!strncmp(file, pkglib_path, length) &&
        (file[length] == '/' || file[length] == '\\') &&
        !strcmp(file + length + 1, "vector")) {
        error_text[0] = 0;
        return &vector_handle;
    }
    if (!strcmp(base,"plpgsql") || !strcmp(base,"plpgsql.dll")) {
        UINT previous = load_error_mode_begin();
        void *handle = pgl_ext_dlopen(file);
        load_error_mode_end(previous);
        if (!handle) snprintf(error_text,sizeof(error_text),"PgInline Windows: static PL/pgSQL registry missing");
        else error_text[0] = 0;
        return handle;
    }
    wchar_t *canonical = staged_canonical(file);
    if (canonical) {
        /* Load exactly the identity-checked canonical file. */
        UINT previous = load_error_mode_begin();
        HMODULE module = LoadLibraryW(canonical);
        if (module && staged_register((void *)module) == 0) {
            load_error_mode_end(previous);
            free(canonical);
            error_text[0] = 0;
            return (void *)module;
        }
        if (module) FreeLibrary(module);
        load_error_mode_end(previous);
        free(canonical);
        snprintf(error_text,sizeof(error_text),"PgInline Windows: staged library failed to load");
        return NULL;
    }
    snprintf(error_text,sizeof(error_text),"PgInline Windows: extension is not in the reviewed static registry");
    return NULL;
}
void *dlsym(void *handle,const char *symbol)
{
    /* Provenance first: only a handle returned by an accepted staged
     * dlopen may resolve through GetProcAddress on that originating
     * handle, and the OS loader bounds that lookup to the originating
     * module's own exports. */
    if (staged_find(handle)) {
        void *result = symbol ? (void *)GetProcAddress((HMODULE)handle, symbol) : NULL;
        if (!result) snprintf(error_text,sizeof(error_text),"PgInline Windows: staged extension symbol not found");
        else error_text[0] = 0;
        return result;
    }
    void *result = handle == &vector_handle ? pginline_vector_symbol(symbol) : pgl_ext_dlsym(handle,symbol);
    if (!result) snprintf(error_text,sizeof(error_text),"PgInline Windows: static extension symbol not found");
    else error_text[0] = 0;
    return result;
}
int dlclose(void *handle)
{
    staged_entry *staged = staged_find(handle);
    if (staged) {
        HMODULE module = (HMODULE)staged->handle;
        if (--staged->refs == 0) {
            staged->handle = NULL;
            staged->refs = 0;
        }
        if (FreeLibrary(module)) { error_text[0] = 0; return 0; }
        snprintf(error_text,sizeof(error_text),"PgInline Windows: staged extension handle close failed");
        return 1;
    }
    if (handle == &vector_handle) { error_text[0] = 0; return 0; }
    if (!pgl_ext_dlclose(handle)) {
        snprintf(error_text,sizeof(error_text),"PgInline Windows: unknown extension handle");
        return 1;
    }
    error_text[0] = 0;
    return 0;
}
