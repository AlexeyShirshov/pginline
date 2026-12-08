# Reproducible native engine build (Linux x64 and ARM64)

The PoC previously consumed a prebuilt archive from pglite-rs. The default development and CI path now builds the C engine from source. [native/upstream.lock](../native/upstream.lock) pins both source revisions:

| Source | Revision |
|---|---|
| pglite-rs native build recipe, C compatibility sources and patches | `0062c8c2fec03e389f8c2e8cad18391ecf0d53bd` |
| postgres-pglite (PostgreSQL 17.5) | `06c837c6a30335169df786c610ed224bc51d81c0` |

The first revision is the source of the previously tested engine release `engine-06c837c6a303-p3`. Its Git submodule reference is checked against the explicit PostgreSQL revision; both sources are fetched over HTTPS by exact commit, not a moving branch/tag. The upstream native build recipe and patches are reused as pinned source inputs (MIT), with strict patch application. No upstream Rust crate is built, no JS/WASM toolchain is used, and no prebuilt engine archive is downloaded. PgInline's C bridge is maintained separately in `native/src/`; upstream patch files remain upstream. The recipe compiles PIC C objects, builds the static intermediate archive, installs matching PostgreSQL resources and links the archive into `libpginline.so` with CMake. GCC and a libc locale build are selected; ICU/extension parity and other toolchains are later work.

## Build and run

On Ubuntu Linux x64, ARM64 or compatible WSL with the .NET 10 SDK installed, as an unprivileged user:

```bash
sudo apt-get update
sudo apt-get install -y git gcc make binutils bison flex cmake zlib1g-dev libssl-dev pkg-config strace python3

# Build from sources and run the complete baseline suite.
bash scripts/smoke-linux.sh

# Or build into a fresh output directory and reuse it locally.
bash scripts/build-native-linux.sh artifacts/native-linux-x64
bash scripts/smoke-linux.sh artifacts/native-linux-x64
```

The native build directory must be empty and its path must not contain whitespace (upstream make limitation). No working source tree is overwritten. A normal CI smoke run builds a fresh engine. Output:
- `bridge/libpginline.so`: native C ABI plus PostgreSQL engine.
- `pglite-rs/native/out/install/`: matching runtime resources, including `share/postgresql`, native modules and temporary test bootstrap executables.
- `upstream-build.log`, `build-info.txt`: build log, exact revisions, tool versions, upstream patch hashes, engine version and final library hash.
- `notices/`: copied MIT and PostgreSQL copyright notices.
- `package/`: staged architecture-specific native library, relocatable runtime resources, build-time clean template archive, hashes, source/patch provenance and third-party notices. The package staging directory includes no postgres or initdb executable.

The build-time staging step creates a pristine template using the matching initdb and pg_controldata. The smoke host initializes a new cluster from that template entirely in-process, executes SQL, closes it, and opens the same data in a second independent process. PID and Linux process tracing cover both initialization and SQL execution. The raw bootstrap entry point is not ported; see [bootstrap and lifecycle](bootstrap-lifecycle.md). See [host-state audit](host-state-audit.md). Results and provenance are uploaded by CI. This is a reproducible procedure with pinned source and recorded tools, not a guarantee of byte-identical builds across different compiler versions or OS images.

## Updating the engine

Review the upstream source commit, its native patches and licenses. Update both revisions and expected version in `native/upstream.lock`, update the parity matrix engine version and smoke version assertion together, and run a clean source-build regression suite. Record intentional PgInline patches separately, never modify the pinned upstream tree by hand. If patches no longer apply, fail the build and review the change. Rebuild extension modules/runtime resources against the selected engine; do not mix release assets from different revisions.

## pgvector module

The lock pins pgvector 0.8.2 at commit cab9da72c04353f143bb06b42ab70a403daac64a. The build checks out this exact commit, compiles the explicit upstream Makefile's C source inventory with matching configured PostgreSQL headers, portable CPU flags (no -march=native), PIC, and links vector.so against libpginline.so with unresolved symbols forbidden. No system pg_config or installed PostgreSQL is used. The runtime contains vector.so, vector.control, exact-version installation SQL, upgrade scripts and its original license. The build checks the ELF dependency and loads the module with RTLD_LOCAL, verifying it resolves the same PostgreSQL symbol address without promoting symbols to the process global scope. Native smoke and a clean NuGet consumer exercise CREATE EXTENSION and index queries. The seed remains unmodified; callers explicitly CREATE EXTENSION in each database.

## Licenses

PgInline's own source is MIT. The native pglite-rs recipe/patches are MIT (see `native/licenses/pglite-rs-LICENSE`); PostgreSQL source carries the PostgreSQL license (see `native/licenses/postgresql-COPYRIGHT`). pgvector retains its original PostgreSQL-style license. Preserve upstream file notices. The build copies the original notices from the exact pinned checkouts. System zlib/libc and other platform libraries are not bundled by this milestone. The 0.1.2 package stage includes the original PostgreSQL and pglite-rs copyright texts, regex copyright, notice-bearing getopt/crypto/CRC/timezone sources, upstream revision and patch provenance, and records actual OS-provided dynamic dependencies. Further platform/extension redistribution audits remain #21.

## PgInline-specific patches

The source build applies all checked-in `native/patches/*.patch` before upstream native patches, including the private embedded startup, synthetic relocatable runtime-path anchor ABI v5 cooperative interrupt/latch polling hook and ABI v6 batch parse-tree guard and ABI v7 COPY transport guard. CMake receives matching PostgreSQL source and configured-build headers to compile the diagnostics adapter and private PostgreSQL getopt sources. The build provenance includes the local patch checksum. See [native ABI](native-abi.md) for the Linux/glibc host-isolation contract.

## Pack and test the actual NuGet artifact

```bash
# Collect each tested package/ directory under artifacts/combined/<rid> first.
bash scripts/pack-linux.sh artifacts/combined 0.1.7 artifacts/nupkgs
bash scripts/smoke-nuget-linux.sh artifacts/nupkgs 0.1.7
```

The test restores a fresh .NET project from the local package only, runs ordinary build and publish outputs and verifies that no runtime PostgreSQL executable, compiler, environment override or child server is required. The source-built runtime targets Ubuntu 24.04/glibc 2.39, Linux x64 and ARM64 JIT, Linux 5.9+ private descriptor tables, and system zlib; other platforms are not claimed.

## Native AOT consumer regression (0.1.8 development)

Install clang and zlib1g-dev, then use `bash scripts/smoke-aot-linux.sh artifacts/nupkgs <candidate-version>` on each supported architecture. The test publishes an executable from a clean package-reference project, executes the full managed smoke without a dotnet host, and preserves failure logs. See [runtime validation](runtime-validation.md).
