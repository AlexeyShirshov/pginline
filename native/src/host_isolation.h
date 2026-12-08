#ifndef PGINLINE_HOST_ISOLATION_H
#define PGINLINE_HOST_ISOLATION_H
int pginline_worker_isolate(const char *data_dir);
int pginline_worker_release(void);
int pginline_set_runtime_path(const char *program);
int pginline_env_set(const char *name, const char *value);
void pginline_install_diagnostics(void);
void pginline_clear_diagnostics(void);
const char *pginline_diagnostic(void);
#endif
