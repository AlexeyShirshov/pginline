/* Single-engine environment/locale scope. Only the owner thread calls it.
 * The plain data symbols are private to the archive, not host libc globals.
 */
#ifndef PGINLINE_DARWIN_ENVIRONMENT_H
#define PGINLINE_DARWIN_ENVIRONMENT_H
#include <stdint.h>
typedef struct {
    uint64_t reads, writes, locale_calls, utc_calls;
} pginline_darwin_environment_counts;
int pginline_darwin_environment_begin(void);
int pginline_darwin_environment_end(pginline_darwin_environment_counts *counts);
char *pginline_darwin_redirect_getenv(const char *name);
int pginline_darwin_redirect_setenv(const char *name, const char *value, int overwrite);
int pginline_darwin_redirect_unsetenv(const char *name);
char *pginline_darwin_redirect_setlocale(int category, const char *name);
extern char **pginline_darwin_redirect_environ;
extern int pginline_darwin_redirect_optind, pginline_darwin_redirect_opterr;
extern int pginline_darwin_redirect_optopt, pginline_darwin_redirect_optreset;
extern char *pginline_darwin_redirect_optarg;
int pginline_darwin_redirect_getopt(int argc, char *const argv[], const char *options);
#endif
