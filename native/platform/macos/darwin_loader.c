/* The native archive includes the exact configured PostgreSQL PL/pgSQL
 * objects. Return only reviewed symbol addresses for the canonical
 * locator under pkglib_path. No fallback to dlopen/dlsym. */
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
static char plpgsql_handle;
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
    if (!prefix || !file || strncmp(file, pkglib_path, prefix) ||
        strcmp(file + prefix, "/plpgsql.dylib")) {
        rejected("PgInline Darwin: library is not in the reviewed static registry");
        return NULL;
    }
    error_text = NULL;
    ++counts.opens;
    return &plpgsql_handle;
}
void *pginline_darwin_redirect_dlsym(void *handle, const char *symbol)
{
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
    if (handle != &plpgsql_handle) {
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
