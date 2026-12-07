/* Only this translation unit depends on PostgreSQL's private error layout. */
#include "postgres.h"
#include "utils/elog.h"
#include "miscadmin.h"
#include <string.h>
#include "host_isolation.h"
#include <stdio.h>

static char diagnostic[4096];

static void capture_log(ErrorData *error)
{
    if (error->elevel >= ERROR)
        snprintf(diagnostic, sizeof(diagnostic), "PostgreSQL [%s] %s: %s",
                 unpack_sql_state(error->sqlerrcode), error_severity(error->elevel),
                 error->message ? error->message : "Unknown engine error");
    /* No global stderr redirection. Frontend ErrorResponse is unaffected. */
    error->output_to_server = false;
}

void pginline_install_diagnostics(void) { emit_log_hook = capture_log; }
void pginline_clear_diagnostics(void) { diagnostic[0] = '\0'; }
const char *pginline_diagnostic(void) { return diagnostic[0] ? diagnostic : NULL; }

/* The embedded engine has no postgres executable at runtime. PostgreSQL's
 * relocatable get_share_path/get_pkglib_path need only this absolute anchor. */
int pginline_set_runtime_path(const char *program)
{
    size_t length = strlen(program);
    if (length >= sizeof(my_exec_path))
        return -1;
    memcpy(my_exec_path, program, length + 1);
    return 0;
}
