# Consumer extension fixture (test-only, Linux step A)

Hand-written minimal PostgreSQL C extension used only by the authored
integration tests in `tests/PgInline.IntegrationTests/ConsumerExtensionLiveTests.cs`
(issue #91, step A). It is **not** shipped payload, never enters the NuGet
package or the staged runtime, and is not a copy of bundled vector/plpgsql:
one authored function, `consumer_fixture_value()`, returns the constant text
`pginline-consumer-fixture`.

## Files

- `consumer_fixture.c` — `PG_MODULE_MAGIC`, empty `_PG_init`, one SQL-visible C function.
- `consumer_fixture.control` — `module_pathname = '$libdir/consumer_fixture'`, version 1.0.
- `consumer_fixture--1.0.sql` — creates `consumer_fixture_value()` from `$libdir/consumer_fixture`.

## Build (CI native/test build, Linux only)

The fixture must be built against the pinned PostgreSQL 17.5 configured
headers (the same build tree the engine build uses, e.g.
`<native-build>/pglite-rs/native/out/build` plus the pinned source include
dir) and **linked against the staged `libpginline.so`** so its backend
symbols resolve from the embedded engine instance (step A2 audit: bundled
vector/plpgsql are relinked exactly this way; a stock `pg_config` build
with no backend link fails closed at load with undefined symbols under the
embedded `RTLD_LOCAL` contract):

```sh
gcc -O2 -fPIC -D_GNU_SOURCE \
    -I"$PG_BUILD_INCLUDE" -I"$PG_SOURCE_INCLUDE" \
    -c consumer_fixture.c -o consumer_fixture.o
gcc -shared -Wl,-z,defs -Wl,-Bsymbolic -o consumer_fixture.so \
    consumer_fixture.o "$STAGE/native/libpginline.so" -lm
readelf -d consumer_fixture.so | grep -q 'Shared library: \[libpginline.so\]'
```

CI places the three artifacts (`consumer_fixture.so`,
`consumer_fixture.control`, `consumer_fixture--1.0.sql`) in one directory
and points the integration tests at it with `PGINLINE_CONSUMER_FIXTURE_DIR`.
The tests stage them through `PgConsumerExtensionSet` (hash-pinned),
`CREATE EXTENSION consumer_fixture`, call the function, dispose/reopen
with state preserved, and assert unstaged `LOAD` forms are rejected.

## Status

Authored in step A with local compile evidence recorded under
`.pdca/issue-91/rv3/`; live execution is the CI remainder (per-RID Linux
pipeline) and is not claimed by this directory.
