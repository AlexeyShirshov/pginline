/* Reviewed static extension registry. No OS dynamic loading. */
#ifndef PGINLINE_DARWIN_LOADER_H
#define PGINLINE_DARWIN_LOADER_H
#include <stdint.h>
typedef struct {
    uint64_t opens, symbols, rejected;
} pginline_darwin_loader_counts;
void pginline_darwin_loader_snapshot(pginline_darwin_loader_counts *out);
void *pginline_darwin_redirect_dlopen(const char *file, int mode);
void *pginline_darwin_redirect_dlsym(void *handle, const char *symbol);
int pginline_darwin_redirect_dlclose(void *handle);
char *pginline_darwin_redirect_dlerror(void);
#endif
