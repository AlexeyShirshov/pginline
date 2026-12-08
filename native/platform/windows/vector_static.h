#ifndef PGINLINE_VECTOR_STATIC_WINDOWS_H
#define PGINLINE_VECTOR_STATIC_WINDOWS_H
/* Compile the pinned extension against the exact configured PG backend.
 * Static functions resolve to the same engine; do not publish extension
 * entry points as ordinary DLL exports. Namespace the two module entries
 * shared by all PostgreSQL extensions before fmgr.h defines its macros. */
#include "postgres.h"
#undef PGDLLEXPORT
#define PGDLLEXPORT
#define Pg_magic_func pginline_vector_magic
#define _PG_init pginline_vector_init
#endif
