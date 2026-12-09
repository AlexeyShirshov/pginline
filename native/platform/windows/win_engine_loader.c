/* The experimental Windows provider only exposes the statically linked
 * reviewed PL/pgSQL and pgvector extensions. Never fall back to LoadLibrary for a SQL
 * LOAD request or an arbitrary C function. The registry uses the same
 * embedded backend globals, not an external PostgreSQL executable. */
#include "postgres.h"
#include "miscadmin.h"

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

char *dlerror(void) { return error_text[0] ? error_text : NULL; }
void *dlopen(const char *file,int mode)
{
    (void)mode;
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
    if (strcmp(base,"plpgsql") && strcmp(base,"plpgsql.dll")) {
        snprintf(error_text,sizeof(error_text),"PgInline Windows: extension is not in the reviewed static registry");
        return NULL;
    }
    void *handle = pgl_ext_dlopen(file);
    if (!handle) snprintf(error_text,sizeof(error_text),"PgInline Windows: static PL/pgSQL registry missing");
    else error_text[0] = 0;
    return handle;
}
void *dlsym(void *handle,const char *symbol)
{
    void *result = handle == &vector_handle ? pginline_vector_symbol(symbol) : pgl_ext_dlsym(handle,symbol);
    if (!result) snprintf(error_text,sizeof(error_text),"PgInline Windows: static extension symbol not found");
    else error_text[0] = 0;
    return result;
}
int dlclose(void *handle)
{
    if (handle == &vector_handle) { error_text[0] = 0; return 0; }
    if (!pgl_ext_dlclose(handle)) {
        snprintf(error_text,sizeof(error_text),"PgInline Windows: unknown extension handle");
        return 1;
    }
    error_text[0] = 0;
    return 0;
}
