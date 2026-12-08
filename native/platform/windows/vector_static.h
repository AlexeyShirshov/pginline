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
/* Fail at compile time if halfvec did not select the portable upstream
 * software conversion branch, or if target feature macros drift. */
#include "halfvec.h"
#if defined(FLT16_SUPPORT) || defined(F16C_SUPPORT) || defined(HALFVEC_DISPATCH) || defined(USE_DISPATCH) || defined(__AVX__) || defined(__AVX2__) || defined(__F16C__) || defined(__FMA__)
#error "Static Windows pgvector requires baseline x64 and software half conversion"
#endif
StaticAssertDecl(sizeof(half) == sizeof(uint16), "Unexpected halfvec storage ABI");
#endif
