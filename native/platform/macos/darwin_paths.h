/* Logical pathname scope, private to one engine thread.
 * Does not change process cwd. Tracks file descriptors, streams and directory ownership.
 */
#ifndef PGINLINE_DARWIN_PATHS_H
#define PGINLINE_DARWIN_PATHS_H
#include <stdbool.h>
#include <stdint.h>

typedef struct {
    uint64_t cwd_changes, cwd_reads, relative_paths, path_calls;
    uint64_t file_opens, directory_opens, rejected_stdio;
    uint64_t resources_opened, resources_closed, cleanup_closed, foreign_rejected;
    uint64_t mappings_opened, mappings_closed, mapping_rejected, umask_calls, denied_process_ops;
    uint64_t io_calls, io_rejected, network_rejected, local_socketpairs;
    uint64_t address_calls, address_rejected;
} pginline_darwin_path_counts;

int pginline_darwin_paths_begin(const char *absolute_root);
int pginline_darwin_paths_end(pginline_darwin_path_counts *counts);
#endif
