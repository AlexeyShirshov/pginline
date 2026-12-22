/* Shared bridge platform entry points, backed by the reviewed Windows
 * pathname/resource/env/signal scope. This is an experimental DLL build,
 * not a published Windows RID. All startup and cleanup occur on its worker. */
#include "../../src/host_isolation.h"
#include "win_engine_loader.h"
#include "win_engine_paths.h"
#include <errno.h>
#include <stdio.h>
#include <string.h>
#include <windows.h>

extern bool pginline_win_signals_shutdown(void);
static _Thread_local bool scope_started;

int pginline_worker_isolate(const char *data_dir)
{
    if (!pginline_win_engine_paths_begin(data_dir)) return EIO;
    scope_started = true;
    return 0;
}
int pginline_env_set(const char *name, const char *value)
{
    return pginline_win_engine_env_set(name,value) ? 0 : -1;
}
int pginline_worker_release(void)
{
    if (!scope_started) return 0;
    /* Forget staged-extension provenance/roots recorded by the bridge at
     * open (step C); runs before the other scopes unwind, as on macOS. */
    pginline_win_loader_clear_staged();
    if (!pginline_win_signals_shutdown()) return EIO;
    pginline_win_path_counts counts;
    bool ok = pginline_win_engine_paths_end(&counts);
    scope_started = false;
    /* Unlike the standalone C probe, there are no deliberate foreign-close
     * attempts from the provider. Any rejected resource close is a defect. */
    return ok && counts.resources_opened == counts.resources_closed &&
           counts.kernel_opened == counts.kernel_closed &&
           counts.memory_opened == counts.memory_closed &&
           counts.foreign_rejected == 0 && counts.untracked_nonfile_closes == 0
        ? 0 : EIO;
}
