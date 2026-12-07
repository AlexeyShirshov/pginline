/* Only this translation unit depends on PostgreSQL's private error layout. */
#include "postgres.h"
#include "utils/elog.h"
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
