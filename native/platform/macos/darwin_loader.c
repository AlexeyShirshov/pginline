/* The native archive contains reviewed PL/pgSQL and pgvector objects.
 * Return only reviewed symbols for canonical locators under pkglib_path.
 * Never fall back to the operating system dynamic loader for bundled
 * modules, whose fake handles below are unchanged.
 *
 * Step B (issue #91) staged consumer acceptance, macOS analogue of the
 * Linux step-A rule: the bridge/worker records the cluster data directory
 * at engine open. A dlopen from the static engine archive for any library
 * other than the exact bundled locators is allowed only when the canonical
 * file lies directly inside canonical pkglib_path and
 * `lib/postgresql/<name>` is present in the managed tracking record
 * .pginline-consumer-extensions.json in that data directory (the file name
 * must match ConsumerExtensionStaging.TrackingFileName on the managed
 * side). Managed staging hash-verifies the bytes before and after
 * placement; native checks canonical path + tracking membership. A
 * same-user writer who can replace a staged file can equally rewrite the
 * tracking record and cluster config in the same directories, so the hash
 * is not re-verified here; loaded code is never sandboxed. Anything else —
 * a manually placed pkglib file, an unstaged absolute path, a $libdir load
 * with no staging for this data directory — is rejected with EPERM before
 * the real dlopen.
 *
 * Provenance: an accepted staged dlopen's real handle is recorded in the
 * map below. dlsym serves a staged handle only through the real dlsym on
 * that originating handle, so dyld itself bounds lookup to symbols the
 * accepted module exports; no allowlist expansion and no global
 * (RTLD_DEFAULT) lookup is opened. Bundled fake handles keep the previous
 * registry rules exactly. Note the step-B symbol audit: the provider
 * dylib currently exports only the 13 ABI symbols, so a consumer module
 * that references backend symbols fails closed at dyld load until a
 * future bounded export/ABI gate; this loader policy does not change
 * that exported surface (ABI 8 preserved). */
#include "darwin_loader.h"
#include <dlfcn.h>
#include <errno.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>

extern char pkglib_path[];
extern void Pg_magic_func(void);
extern void _PG_init(void);
extern void plpgsql_call_handler(void);
extern void plpgsql_inline_handler(void);
extern void plpgsql_validator(void);
extern void pg_finfo_plpgsql_call_handler(void);
extern void pg_finfo_plpgsql_inline_handler(void);
extern void pg_finfo_plpgsql_validator(void);
extern void *pginline_vector_symbol(const char *name);
static char plpgsql_handle, vector_handle;
static _Thread_local char *error_text;
static _Thread_local pginline_darwin_loader_counts counts;

typedef struct { const char *name; void (*function)(void); } entry;
#define ENTRY(name) {#name, name}
static const entry plpgsql_entries[] = {
    ENTRY(Pg_magic_func), ENTRY(_PG_init), ENTRY(plpgsql_call_handler),
    ENTRY(plpgsql_inline_handler), ENTRY(plpgsql_validator),
    ENTRY(pg_finfo_plpgsql_call_handler), ENTRY(pg_finfo_plpgsql_inline_handler),
    ENTRY(pg_finfo_plpgsql_validator)
};

/* Staged-identity state. Engine calls run on the one worker thread (the
 * isolate/release pair and every archive dlopen/dlsym call share it), so
 * plain statics match the Linux host_isolation roots. */
static char *staged_data_dir;
typedef struct { void *handle; unsigned refs; } staged_entry;
static staged_entry staged_handles[16];

void pginline_darwin_loader_snapshot(pginline_darwin_loader_counts *out)
{
    if (out) *out = counts;
}
static void rejected(char *message)
{
    error_text = message;
    ++counts.rejected;
    errno = EPERM;
}

int pginline_darwin_loader_set_staged_data_dir(const char *data_dir)
{
    if (!data_dir || !*data_dir) { errno = EINVAL; return -1; }
    char *copy = strdup(data_dir);
    if (!copy) return -1;
    free(staged_data_dir);
    staged_data_dir = copy;
    return 0;
}

void pginline_darwin_loader_clear_staged(void)
{
    /* Forget staged handles without a forced real dlclose: dyld keeps the
     * images loaded across sequential lifetimes in this process, and a
     * later staged dlopen re-registers the same handle. An unstaged load
     * still rejects at the identity gate before dyld is consulted. */
    free(staged_data_dir);
    staged_data_dir = NULL;
    memset(staged_handles, 0, sizeof(staged_handles));
}

static char *canonical_candidate(const char *path, const char *suffix)
{
    char *canonical = realpath(path, NULL);
    if (canonical || !suffix) return canonical;
    /* PostgreSQL appends the loadable suffix in dfmgr before dlopen; retry
     * the suffixed name defensively. A missing file still fails closed,
     * and identity is judged on the resolved file either way. */
    size_t length = strlen(path) + strlen(suffix) + 1;
    char *suffixed = malloc(length);
    if (!suffixed) return NULL;
    snprintf(suffixed, length, "%s%s", path, suffix);
    canonical = realpath(suffixed, NULL);
    free(suffixed);
    return canonical;
}

/* Targeted scan of the managed tracking record (fixed schema-1 shape,
 * written atomically; paths are validated plain relative paths with no
 * escapes). Missing, oversized or malformed records fail closed. Mirrors
 * the Linux step-A reader in native/src/host_isolation.c. */
static int tracking_lists(const char *relative)
{
    if (!staged_data_dir || !relative) return 0;
    static const char name[] = "/.pginline-consumer-extensions.json";
    size_t length = strlen(staged_data_dir) + strlen(name) + 1;
    char *path = malloc(length);
    if (!path) return 0;
    snprintf(path, length, "%s%s", staged_data_dir, name);
    FILE *file = fopen(path, "r");
    free(path);
    if (!file) return 0;
    struct stat st;
    if (fstat(fileno(file), &st) != 0 || st.st_size < 0 ||
        st.st_size > 256u * 1024u) { fclose(file); return 0; }
    char *text = malloc((size_t)st.st_size + 1);
    if (!text) { fclose(file); return 0; }
    size_t got = fread(text, 1, (size_t)st.st_size, file);
    fclose(file);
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

/* Returns the malloc'd canonical path to load when `file` is a staged
 * consumer library for the active data directory, or NULL (fail closed).
 * The file must lie directly inside canonical pkglib_path. */
static char *staged_canonical(const char *file)
{
    if (!staged_data_dir || !file || !*file || !pkglib_path[0]) return NULL;
    char *canonical = canonical_candidate(file, ".dylib");
    if (!canonical && !strchr(file, '/')) {
        /* Bare names reach dlopen already expanded by PostgreSQL against
         * the pkglib search path; attribute them there. */
        size_t length = strlen(pkglib_path) + 1 + strlen(file) + 1;
        char *candidate = malloc(length);
        if (!candidate) return NULL;
        snprintf(candidate, length, "%s/%s", pkglib_path, file);
        canonical = canonical_candidate(candidate, ".dylib");
        free(candidate);
    }
    if (!canonical) return NULL;
    char *canonical_pkglib = realpath(pkglib_path, NULL);
    int allowed = 0;
    if (canonical_pkglib) {
        const char *slash = strrchr(canonical, '/');
        if (slash && (size_t)(slash - canonical) == strlen(canonical_pkglib) &&
            !strncmp(canonical, canonical_pkglib, (size_t)(slash - canonical))) {
            const char *base = slash + 1;
            if (strcmp(base, "plpgsql.dylib") && strcmp(base, "vector.dylib")) {
                size_t relative_length = strlen("lib/postgresql/") + strlen(base) + 1;
                char *relative = malloc(relative_length);
                if (relative) {
                    snprintf(relative, relative_length, "lib/postgresql/%s", base);
                    allowed = tracking_lists(relative);
                    free(relative);
                }
            }
        }
        free(canonical_pkglib);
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

void *pginline_darwin_redirect_dlopen(const char *file, int mode)
{
    size_t prefix = strlen(pkglib_path);
    if (prefix && file && !strncmp(file, pkglib_path, prefix)) {
        const char *locator = file + prefix;
        void *handle = NULL;
        if (!strcmp(locator, "/plpgsql.dylib")) handle = &plpgsql_handle;
        else if (!strcmp(locator, "/vector.dylib")) handle = &vector_handle;
        if (handle) {
            error_text = NULL;
            ++counts.opens;
            return handle;
        }
    }
    char *canonical = staged_canonical(file);
    if (canonical) {
        /* Load exactly the identity-checked canonical file, never
         * promoting its symbols into the global namespace. */
        void *handle = dlopen(canonical, (mode & ~RTLD_GLOBAL) | RTLD_LOCAL);
        free(canonical);
        if (handle && staged_register(handle) == 0) {
            error_text = NULL;
            ++counts.opens;
            return handle;
        }
        if (handle) (void)dlclose(handle);
        rejected("PgInline Darwin: staged library failed to load");
        return NULL;
    }
    rejected("PgInline Darwin: library is not in the reviewed static registry");
    return NULL;
}
void *pginline_darwin_redirect_dlsym(void *handle, const char *symbol)
{
    /* Provenance first: only a handle returned by an accepted staged
     * dlopen may resolve through the real dlsym, and dyld bounds that
     * lookup to the originating module's own exports. */
    staged_entry *staged = staged_find(handle);
    if (staged && symbol) {
        void *address = dlsym(handle, symbol);
        if (address) {
            error_text = NULL;
            ++counts.symbols;
            return address;
        }
        rejected("PgInline Darwin: staged extension symbol not found");
        return NULL;
    }
    if (handle == &vector_handle && symbol) {
        void *address = pginline_vector_symbol(symbol);
        if (address) {
            error_text = NULL;
            ++counts.symbols;
            return address;
        }
    }
    if (handle == &plpgsql_handle && symbol) {
        for (size_t i = 0; i < sizeof(plpgsql_entries)/sizeof(plpgsql_entries[0]); ++i) {
            if (!strcmp(symbol, plpgsql_entries[i].name)) {
                error_text = NULL;
                ++counts.symbols;
                return (void *)plpgsql_entries[i].function;
            }
        }
    }
    rejected("PgInline Darwin: static extension symbol not found");
    return NULL;
}
int pginline_darwin_redirect_dlclose(void *handle)
{
    staged_entry *staged = staged_find(handle);
    if (staged) {
        void *real_handle = staged->handle;
        if (--staged->refs == 0) {
            staged->handle = NULL;
            staged->refs = 0;
        }
        if (dlclose(real_handle) == 0) {
            error_text = NULL;
            return 0;
        }
        rejected("PgInline Darwin: staged extension handle close failed");
        return -1;
    }
    if (handle != &plpgsql_handle && handle != &vector_handle) {
        rejected("PgInline Darwin: unknown extension handle");
        return -1;
    }
    error_text = NULL;
    return 0;
}
char *pginline_darwin_redirect_dlerror(void)
{
    char *result = error_text;
    error_text = NULL;
    return result;
}
