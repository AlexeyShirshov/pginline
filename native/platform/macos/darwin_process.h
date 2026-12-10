/* Private single-owner System V semaphore and process service adapter.
 * Only the rewritten engine archive uses these functions. */
#ifndef PGINLINE_DARWIN_PROCESS_H
#define PGINLINE_DARWIN_PROCESS_H
#include "pg_config.h"
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ipc.h>
#include <sys/sem.h>
#ifndef HAVE_UNION_SEMUN
union semun {
    int val;
    struct semid_ds *buf;
    unsigned short *array;
};
#endif
typedef struct {
    uint64_t sets_created, sets_removed, sets_cleanup, operations, controls;
    uint64_t would_block, rejected, logging, program_denied, contained_exits;
} pginline_darwin_process_counts;
int pginline_darwin_process_begin(void);
int pginline_darwin_process_end(pginline_darwin_process_counts *);
int pginline_darwin_redirect_semget(key_t, int, int);
int pginline_darwin_redirect_semctl(int, int, int, ...);
int pginline_darwin_redirect_semop(int, struct sembuf *, size_t);
void pginline_darwin_redirect_openlog(const char *, int, int);
void pginline_darwin_redirect_closelog(void);
void pginline_darwin_redirect_syslog(int, const char *, ...);
FILE *pginline_darwin_redirect_popen(const char *, const char *);
int pginline_darwin_redirect_pclose(FILE *);
_Noreturn void pginline_darwin_redirect__exit(int);
#endif
