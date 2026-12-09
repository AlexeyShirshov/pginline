#ifndef PGINLINE_VECTOR_STATIC_DARWIN_H
#define PGINLINE_VECTOR_STATIC_DARWIN_H
/* Match the private PostgreSQL backend, not a separate installed server.
 * Namespace the two extension module entries to coexist with PL/pgSQL. */
#include "postgres.h"
#define Pg_magic_func pginline_vector_magic
#define _PG_init pginline_vector_init
#include "halfvec.h"
/* Use the pinned upstream software half conversion on both native RIDs.
 * No runtime SIMD dispatch or CPU-specific instruction-set dependency. */
#if defined(FLT16_SUPPORT) || defined(F16C_SUPPORT) || defined(HALFVEC_DISPATCH) || defined(USE_DISPATCH) || defined(__AVX__) || defined(__AVX2__) || defined(__F16C__) || defined(__FMA__)
#error "Static Darwin pgvector requires portable software half conversion and baseline ISA"
#endif
StaticAssertDecl(sizeof(half) == sizeof(uint16), "Unexpected halfvec storage ABI");
#endif
