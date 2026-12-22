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
 * macOS (step D export gate, ABI 9): build-macos.sh links this fixture
 * two-level against the provider libpginline.dylib (-lpginline), whose
 * generated bounded archive PG export set resolves backend references
 * such as cstring_to_text at link time. The former stock
 * -undefined dynamic_lookup build remains a fail-closed negative case;
 * nothing here claims live macOS load (CI restaging remainder).
 *
 * Windows (step D export gate, ABI 9): build-windows.sh links this
 * fixture against the provider import library produced from the same
 * exported surface (13 dllexport ABI symbols plus the generated .def
 * PG set on pginline_native.dll), so __imp_cstring_to_text resolves
 * against the already-loaded engine instance. A stock build with
 * unresolved symbols permitted remains a fail-closed negative case;
 * nothing here claims live Windows load (CI restaging remainder).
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
