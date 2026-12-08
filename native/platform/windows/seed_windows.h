#ifndef PGINLINE_SEED_WINDOWS_H
#define PGINLINE_SEED_WINDOWS_H
#include <stdbool.h>
/* Prepare only a private, disposable build-time seed copy marked by
 * .pginline-seed-copy. Caller must discard the whole staging tree on error.
 * Not an existing-database repair API; no managed publishing path yet. */
bool pginline_win_prepare_seed(const char *absolute_path, const char **stage);
#endif
