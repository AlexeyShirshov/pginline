# Platform support: 0.1.7

The release candidate targets real Linux x64 and ARM64 hosts, little-endian ELF64, glibc >= 2.39 and Linux >= 5.9 with unshare/close_range available to the isolated worker. Ubuntu 24.04 and ubuntu-24.04-arm are the CI references. CI rejects musl, Windows, macOS, 32-bit and other architectures. CI must pass before these new targets count as validated.

Each target builds PostgreSQL 17.5, PL/pgSQL and pgvector from the same pinned revisions on its own architecture, runs all existing JIT and native tests, and produces its own seed and manifest. One NuGet package contains both native RID assets and separate resource trees. Portable builds retain both resource trees; RID-specific builds select the matching tree. The loader checks process architecture, libc, ABI, native hash and runtime manifest. The package promises no cross-architecture data-directory portability. Use logical export/import instead.

The release gate independently executes the same installed package on both runners before allowing publication. No emulation or ABI-only probe counts as a working native engine.

## Remaining ports

Windows and macOS do not offer the Linux private descriptor table and working-directory isolation contract used by the current engine. Porting the CMake link flags or enabling the managed OS check alone would be insufficient. Each port needs a reviewed replacement for filesystem path resolution, descriptor ownership, CRT/libc state, signals/timers and extension loading, followed by actual same-process SQL, persistence, bootstrap, COPY, pgvector and host-state regression tests. No separate server or WASM fallback is accepted. Track Windows in #17 and macOS in #18; neither is implemented by this Linux increment.

## 0.1.8 increment and port acceptance

CI adds the Linux Native AOT gate independently of the remaining ports. Windows and macOS must pass the same native engine and installed-package tests on real runners before their RID payloads can be added. See [runtime validation](runtime-validation.md#historical-platform-port-requirements). Do not use a successful ABI-only probe, a Linux compatibility layer, or an emulated package as evidence of platform completion.

## 0.1.8 Windows x64 package candidate

The candidate contains win-x64 alongside both Linux RIDs. Actual installed-package JIT/AOT, source-native tests and cross-runtime persistence are required on Windows Server 2022. Windows uses local fixed-drive paths, a conservative 700-byte UTF-8 root bound, private handles/CRT state and statically linked reviewed PL/pgSQL/pgvector. See [Windows port](windows-port.md) for its preview limits. macOS and Windows ARM64 remain unsupported. No candidate platform is declared verified until CI passes.
