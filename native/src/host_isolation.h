#ifndef PGINLINE_HOST_ISOLATION_H
#define PGINLINE_HOST_ISOLATION_H
int pginline_worker_isolate(void);
int pginline_env_set(const char *name, const char *value);
void pginline_install_diagnostics(void);
void pginline_clear_diagnostics(void);
const char *pginline_diagnostic(void);
#endif
