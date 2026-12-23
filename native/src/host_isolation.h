#ifndef PGINLINE_HOST_ISOLATION_H
#define PGINLINE_HOST_ISOLATION_H
int pginline_worker_isolate(const char *data_dir);
int pginline_worker_release(void);
int pginline_set_runtime_path(const char *program);
/* Linux staged-extension identity roots (step A): recorded by the bridge at
 * engine open, consulted by the wrapped dlopen. Defined only in the Linux
 * host_isolation.c; other platforms never call it. Returns 0 or an errno. */
int pginline_set_staged_extension_roots(const char *data_dir, const char *runtime_dir);
int pginline_env_set(const char *name, const char *value);
void pginline_install_diagnostics(void);
void pginline_clear_diagnostics(void);
const char *pginline_diagnostic(void);
#endif
