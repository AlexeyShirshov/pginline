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

`scripts/smoke-linux.sh` builds the fixture with the authored script
`build-linux.sh` (same recipe as above) right before the integration-test
step, places the three artifacts (`consumer_fixture.so`,
`consumer_fixture.control`, `consumer_fixture--1.0.sql`) in one directory,
and points the integration tests at it with `PGINLINE_CONSUMER_FIXTURE_DIR`.
The tests stage them through `PgConsumerExtensionSet` (hash-pinned),
`CREATE EXTENSION consumer_fixture`, call the function, dispose/reopen
with state preserved, and assert unstaged `LOAD` forms are rejected.
Without that wiring the Linux tests fail closed on the unset variable
(CI run 51127183776, linux-arm64) — that failure is what closed the
step-A Linux CI wiring remainder (F-A4-CIWIRE-04).

## macOS build (step B, test-only .dylib)

The same `consumer_fixture.c` builds for macOS with the authored script
in this directory (linked two-level against the provider dylib):

```sh
bash build-macos.sh <pg-build-include> <pg-source-include> <provider-dylib-dir> <out-dir>
# produces consumer_fixture.dylib (+ control/SQL copies) in <out-dir>
```

The script is wired into the macOS port workflow
(`.github/workflows/macos-port.yml`, step "Build consumer extension
fixture dylib") right after the pinned native build, using that build's
configured/source include trees and linking the provider dylib
(`-lpginline`, two-level) from the build's bridge directory; the result
is a CI compile/link artifact only. Step D authored that provider
export gate at ABI 9 (generated bounded archive PG export set), so
the fixture's backend reference (`cstring_to_text`) resolves against
the provider at link time. Live activation — setting
`PGINLINE_CONSUMER_FIXTURE_DIR` for the integration-test step — is not
wired yet: it waits for the CI restaging/run on the rebuilt ABI 9
payload, and enabling it before that run would turn the existing
macOS integration gate red for an unproven live leg. The authored
macOS integration tests skip with this explicit reason while the
variable is unset.

The Linux CI wiring remainder (step A, F-A4-CIWIRE-04) is separate and
is closed by the `build-linux.sh` wiring in `scripts/smoke-linux.sh`, not
by this macOS build step.

## Windows build (step C, test-only .dll)

The same `consumer_fixture.c` builds for Windows with the authored script
in this directory (linked against the provider import library), under the MSYS2 UCRT64 shell the Windows port
workflow already uses:

```sh
bash build-windows.sh <pg-build-include> <pg-source-include> <pg-port-win32-include> <provider-import-lib> <out-dir>
# produces consumer_fixture.dll (+ control/SQL copies) in <out-dir>
```

The script is wired into the Windows port workflow
(`.github/workflows/windows-port.yml`, step "Build consumer extension
fixture dll (test-only)") right after the pinned native build, using that
build's configured/source/port-win32 include trees and linking the
provider import library (`libpginline.dll.a` from the build's bridge
directory); the result is a CI compile/link artifact only. Step D
authored that provider export gate at ABI 9 (generated bounded archive
PG `.def` set on `pginline_native.dll`), so the fixture's backend
reference (`__imp_cstring_to_text`) resolves against the provider
import library at link time. Live activation — setting
`PGINLINE_CONSUMER_FIXTURE_DIR` for the integration-test step — is not
wired yet: it waits for the CI restaging/run on the rebuilt ABI 9
payload, and enabling it before that run would turn the existing
Windows integration gate red for an unproven live leg. The authored
Windows integration tests skip with this explicit reason while the
variable is unset.

The Linux CI wiring remainder (step A, F-A4-CIWIRE-04) is separate and
is closed by the `build-linux.sh` wiring in `scripts/smoke-linux.sh`, not
by this Windows build step either.

## Status

Authored in step A (Linux), step B (macOS), step C (Windows) and
step D (provider export gate, ABI 9) with
local compile evidence recorded under `.pdca/issue-91/rv3/`; live
execution is the CI remainder (per-RID Linux pipeline; macOS and Windows
on the restaged ABI 9 payloads) and is
not claimed by this directory.
