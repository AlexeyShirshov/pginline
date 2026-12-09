/* The native archive contains reviewed PL/pgSQL and pgvector objects.
 * Return only reviewed symbols for canonical locators under pkglib_path.
 * Never fall back to the operating system dynamic loader. */
#include "darwin_loader.h"
#include <errno.h>
#include <stddef.h>
#include <string.h>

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
void *pginline_darwin_redirect_dlopen(const char *file, int mode)
{
    (void)mode;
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
    rejected("PgInline Darwin: library is not in the reviewed static registry");
    return NULL;
}
void *pginline_darwin_redirect_dlsym(void *handle, const char *symbol)
{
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
