/* The common ABI worker owns the four audited Darwin scopes. The
 * private archive is already rewritten; these host-side calls must not
 * themselves be renamed. Unwind only successfully initialized scopes. */
#include "host_isolation.h"
#include "darwin_paths.h"
#include "darwin_environment.h"
#include "darwin_signals.h"
#include "darwin_process.h"
#include "darwin_loader.h"
#include <errno.h>
#include <stdbool.h>

extern void (*pginline_interrupt_hook)(void);
static _Thread_local bool paths_ready, env_ready, signals_ready, process_ready, loader_ready;

static int scope_error(void) { return errno ? errno : EIO; }

int pginline_worker_isolate(const char *data_dir)
{
    if (paths_ready || env_ready || signals_ready || process_ready || loader_ready) return EBUSY;
    if (pginline_darwin_paths_begin(data_dir)) return scope_error();
    paths_ready = true;
    if (pginline_darwin_environment_begin()) return scope_error();
    env_ready = true;
    if (pginline_darwin_signals_begin()) return scope_error();
    signals_ready = true;
    if (pginline_darwin_process_begin()) return scope_error();
    process_ready = true;
    /* Record the staged-extension tracking identity before backend start
     * (step B, macOS analogue of the Linux bridge roots); the runtime
     * pkglib identity is read from pkglib_path by the loader itself. */
    if (pginline_darwin_loader_set_staged_data_dir(data_dir)) return scope_error();
    loader_ready = true;
    pginline_interrupt_hook = pginline_darwin_poll_signals;
    return 0;
}

int pginline_env_set(const char *name, const char *value)
{
    return pginline_darwin_redirect_setenv(name, value, 1);
}

int pginline_worker_release(void)
{
    int result = 0;
    pginline_interrupt_hook = NULL;
    if (loader_ready) {
        pginline_darwin_loader_clear_staged();
        loader_ready = false;
    }
    if (process_ready) {
        if (pginline_darwin_process_end(NULL) && !result) result = scope_error();
        process_ready = false;
    }
    if (signals_ready) {
        if (pginline_darwin_signals_end(NULL) && !result) result = scope_error();
        signals_ready = false;
    }
    if (env_ready) {
        if (pginline_darwin_environment_end(NULL) && !result) result = scope_error();
        env_ready = false;
    }
    if (paths_ready) {
        if (pginline_darwin_paths_end(NULL) && !result) result = scope_error();
        paths_ready = false;
    }
    return result;
}
