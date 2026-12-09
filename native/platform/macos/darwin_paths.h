/* Logical pathname scope, private to one engine thread.
 * Does not change process cwd. File descriptor ownership is separate.
 */
#ifndef PGINLINE_DARWIN_PATHS_H
#define PGINLINE_DARWIN_PATHS_H
#include <stdbool.h>
#include <stdint.h>

typedef struct {
    uint64_t cwd_changes, cwd_reads, relative_paths, path_calls;
    uint64_t file_opens, directory_opens, rejected_stdio;
} pginline_darwin_path_counts;

int pginline_darwin_paths_begin(const char *absolute_root);
int pginline_darwin_paths_end(pginline_darwin_path_counts *counts);
#endif
