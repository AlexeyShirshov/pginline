/* Reviewed static extension registry (bundled fake/plpgsql handles) plus,
 * since step C (issue #91), staged consumer acceptance: a real
 * LoadLibraryW is allowed only for a canonical pkglib member recorded in
 * the managed tracking file for the active data directory, and
 * GetProcAddress on its handle is bound to that originating handle.
 * Unstaged loads keep the previous rejection. */
#ifndef PGINLINE_WIN_ENGINE_LOADER_H
#define PGINLINE_WIN_ENGINE_LOADER_H
/* Record the active cluster data and runtime directories whose managed
 * consumer-extension tracking record (.pginline-consumer-extensions.json)
 * and runtime lib/postgresql directory gate staged LoadLibrary. Called by
 * the bridge at engine open under _WIN32 (the Linux roots call analogue),
 * cleared by the Windows worker release. Returns 0 or -1 with errno set. */
int pginline_win_loader_set_staged_roots(const char *data_dir, const char *runtime_dir);
void pginline_win_loader_clear_staged(void);
#endif
