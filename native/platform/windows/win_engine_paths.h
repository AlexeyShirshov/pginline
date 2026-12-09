#ifndef PGINLINE_WIN_ENGINE_PATHS_H
#define PGINLINE_WIN_ENGINE_PATHS_H
#include <stdbool.h>
#include <stdint.h>

/* Experimental backend-archive-only pathname routing. Not a public ABI or
 * complete host isolation. Start and stop on the actual engine thread. */
typedef struct pginline_win_path_counts {
    uint64_t resolutions;
    uint64_t relative_resolutions;
    uint64_t cwd_changes;
    uint64_t file_opens;
    uint64_t directory_opens;
    uint64_t resources_opened, resources_closed, handle_to_fd, fd_to_stream;
    uint64_t foreign_rejected, untracked_nonfile_closes, cleanup_closed;
    uint64_t environment_reads, environment_writes;
    uint64_t kernel_opened, kernel_closed, host_state_calls_blocked;
    uint64_t memory_opened, memory_closed;
} pginline_win_path_counts;

bool pginline_win_engine_paths_begin(const char *absolute);
/* Explicit inputs to the engine-private environment; never mutate CRT/OS env. */
bool pginline_win_engine_env_set(const char *name, const char *value);
bool pginline_win_engine_paths_end(pginline_win_path_counts *counts);
#endif
