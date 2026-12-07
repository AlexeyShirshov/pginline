# Reproducible native engine build (Linux x64)

The PoC previously consumed a prebuilt archive from pglite-rs. The default development and CI path now builds the C engine from source. [native/upstream.lock](../native/upstream.lock) pins both source revisions:

| Source | Revision |
|---|---|
| pglite-rs native build recipe, C compatibility sources and patches | `0062c8c2fec03e389f8c2e8cad18391ecf0d53bd` |
| postgres-pglite (PostgreSQL 17.5) | `06c837c6a30335169df786c610ed224bc51d81c0` |

The first revision is the source of the previously tested engine release `engine-06c837c6a303-p3`. Its Git submodule reference is checked against the explicit PostgreSQL revision; both sources are fetched over HTTPS by exact commit, not a moving branch/tag. The upstream native build recipe and patches are reused as pinned source inputs (MIT), with strict patch application. No upstream Rust crate is built, no JS/WASM toolchain is used, and no prebuilt engine archive is downloaded. PgInline's C bridge is maintained separately in `native/src/`; upstream patch files remain upstream. The recipe compiles PIC C objects, builds the static intermediate archive, installs matching PostgreSQL resources and links the archive into `libpginline.so` with CMake. GCC and a libc locale build are selected; ICU/extension parity and other toolchains are later work.

## Build and run

On Ubuntu Linux x64 or WSL with the .NET 10 SDK installed, as an unprivileged user:

```bash
sudo apt-get update
sudo apt-get install -y git gcc make binutils bison flex cmake zlib1g-dev libssl-dev pkg-config strace python3

# Build from sources and run the complete baseline suite.
bash scripts/smoke-linux-x64.sh

# Or build into a fresh output directory and reuse it locally.
bash scripts/build-native-linux-x64.sh artifacts/native-linux-x64
bash scripts/smoke-linux-x64.sh artifacts/native-linux-x64
```

The native build directory must be empty and its path must not contain whitespace (upstream make limitation). No working source tree is overwritten. A normal CI smoke run builds a fresh engine. Output:
- `bridge/libpginline.so`: native C ABI plus PostgreSQL engine.
- `pglite-rs/native/out/install/`: matching runtime resources, including `share/postgresql`, native modules and temporary test bootstrap executables.
- `upstream-build.log`, `build-info.txt`: build log, exact revisions, tool versions, upstream patch hashes, engine version and final library hash.
- `notices/`: copied MIT and PostgreSQL copyright notices.

The baseline prepares a cluster with initdb outside the traced .NET host (#5 is still open), builds the .NET executable, executes SQL in the host, closes it, and opens the same data in a second independent process. No external server or child process during SQL execution: PID is checked and Linux process syscalls are traced. See [host-state audit](host-state-audit.md). Results and provenance are uploaded by CI. This is a reproducible procedure with pinned source and recorded tools, not a guarantee of byte-identical builds across different compiler versions or OS images.

## Updating the engine

Review the upstream source commit, its native patches and licenses. Update both revisions and expected version in `native/upstream.lock`, update the parity matrix engine version and smoke version assertion together, and run a clean source-build regression suite. Record intentional PgInline patches separately, never modify the pinned upstream tree by hand. If patches no longer apply, fail the build and review the change. Rebuild extension modules/runtime resources against the selected engine; do not mix release assets from different revisions.

## Licenses

PgInline's own source is MIT. The native pglite-rs recipe/patches are MIT (see `native/licenses/pglite-rs-LICENSE`); PostgreSQL source carries the PostgreSQL license (see `native/licenses/postgresql-COPYRIGHT`). Preserve upstream file notices. The build copies the original notices from the exact pinned checkouts. System zlib/libc and other platform libraries are not bundled by this milestone. Audit all redistributed components and matching notices before #21 packaging. These build-tree artifacts are not a distributable NuGet release.

## PgInline-specific patches

The source build applies the checked-in `native/patches/0001-private-embedded-startup.patch` before upstream native patches. CMake receives matching PostgreSQL source and configured-build headers to compile the diagnostics adapter and private PostgreSQL getopt sources. The build provenance includes the local patch checksum. See [native ABI](native-abi.md) for the Linux/glibc host-isolation contract.
