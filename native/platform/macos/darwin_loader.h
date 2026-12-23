/* Reviewed static extension registry (bundled fake handles) plus, since
 * step B (issue #91), staged consumer acceptance: a real dlopen is allowed
 * only for a canonical pkglib member recorded in the managed tracking file
 * for the active data directory, and dlsym on its handle is bound to that
 * originating handle. Unstaged loads keep the previous rejection. */
#ifndef PGINLINE_DARWIN_LOADER_H
#define PGINLINE_DARWIN_LOADER_H
#include <stdint.h>
typedef struct {
    uint64_t opens, symbols, rejected;
} pginline_darwin_loader_counts;
void pginline_darwin_loader_snapshot(pginline_darwin_loader_counts *out);
/* Record the active cluster data directory whose managed consumer-extension
 * tracking record (.pginline-consumer-extensions.json) gates staged dlopen.
 * Called by the Darwin worker isolate at engine open, cleared on release.
 * Returns 0 or -1 with errno set. */
int pginline_darwin_loader_set_staged_data_dir(const char *data_dir);
void pginline_darwin_loader_clear_staged(void);
void *pginline_darwin_redirect_dlopen(const char *file, int mode);
void *pginline_darwin_redirect_dlsym(void *handle, const char *symbol);
int pginline_darwin_redirect_dlclose(void *handle);
char *pginline_darwin_redirect_dlerror(void);
#endif
