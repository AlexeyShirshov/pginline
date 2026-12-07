# Native component

The default CMake configuration is still the ABI-only probe. The Linux x64 engine-enabled build uses `scripts/build-native-linux-x64.sh`, which fetches the exact source and embedding-patch revisions from `upstream.lock`, compiles the original PostgreSQL C engine, and links it with the PgInline C bridge.

See [native source build](../docs/native-source-build.md) for build dependencies, provenance, runtime resources and upstream update policy. The upstream C build recipe is reused from a pinned MIT-licensed source revision. Original license notices are preserved in [licenses](licenses/). No prebuilt engine is downloaded in the normal build.

The current native ABI remains experimental. See [provider contract](../docs/provider-contract.md) and [host-state audit](../docs/host-state-audit.md) for design and limitations. The 0.1.2 package stage targets Linux x64 JIT and includes a pristine template and relocatable resources. Other platforms, same-process reopen, arbitrary extensions and production-safe lifecycle remain later work.
