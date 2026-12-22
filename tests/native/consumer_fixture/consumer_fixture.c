/*
 * Test-only authored consumer extension fixture (Linux step A, issue #91).
 *
 * This is NOT shipped payload and NOT a copy of bundled vector/plpgsql:
 * it is a minimal hand-written PostgreSQL C extension built separately by
 * the CI native/test build (see README.md in this directory) and staged
 * through the managed PgConsumerExtensionSet API by
 * tests/PgInline.IntegrationTests/ConsumerExtensionLiveTests.cs.
 *
 * Link contract (step A2 audit): a consumer module for the embedded Linux
 * engine must be linked against libpginline.so (DT_NEEDED), like the
 * bundled vector/plpgsql relinks, because backend symbols are not in the
 * host global scope. A PostgreSQL MODULE_PATHNAME-only build with no
 * backend link fails closed at load time with undefined symbols.
 *
 * macOS (step B2 audit): the same fixture builds stock-style with
 * -undefined dynamic_lookup (build-macos.sh). The provider
 * libpginline.dylib exports only the 13 ABI symbols today, so backend
 * references such as cstring_to_text are nowhere resolvable and dyld
 * fails the staged load closed until a future bounded provider
 * export/ABI gate; nothing here claims live macOS load.
 *
 * Windows (step C3 audit): the same fixture builds stock-style with
 * unresolved backend symbols permitted at link (build-windows.sh). The
 * provider pginline_native.dll exports only the 13 ABI symbols
 * (--exclude-all-symbols; no .def), so __imp_cstring_to_text is nowhere
 * resolvable and LoadLibraryW fails the staged load closed at import
 * resolution until a future bounded provider export/ABI gate exports
 * the archive PG surface; nothing here claims live Windows load.
 */
#include "postgres.h"

#include "fmgr.h"
#include "utils/builtins.h"

PG_MODULE_MAGIC;

PG_FUNCTION_INFO_V1(consumer_fixture_value);

void
_PG_init(void)
{
}

Datum
consumer_fixture_value(PG_FUNCTION_ARGS)
{
	PG_RETURN_TEXT_P(cstring_to_text("pginline-consumer-fixture"));
}
