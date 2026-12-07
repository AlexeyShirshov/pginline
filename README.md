# PgInline

Native in-process PostgreSQL for .NET.

PgInline aims to embed the original PostgreSQL engine directly into a .NET process through a native C ABI, without a separate database server, Docker, or WebAssembly.

Regular .NET JIT execution is the default; Native AOT is an additional target. PgInline exposes its own API, not an ADO.NET provider.

**Status:** Initial scaffold. PostgreSQL integration is not implemented. The current native library only exposes an ABI-version probe.

## Layout

- `src/PgInline` — managed API and internal native interop.
- `native` — C ABI, build configuration, and future PostgreSQL integration.
- `tests/PgInline.Smoke` — executable interop smoke test.
- `docs/architecture.md` — architecture, platform targets and implementation milestones.

## Scaffold build

Requires .NET 10 SDK, CMake 3.20+, and a native C compiler.

```sh
cmake -S native -B artifacts/native
cmake --build artifacts/native --config Release
dotnet build PgInline.slnx
```

Set PGINLINE_NATIVE_PATH to the absolute path of the built shared library and run:

```sh
dotnet run --project tests/PgInline.Smoke
```

See [architecture](docs/architecture.md) for limitations and the next implementation steps.
