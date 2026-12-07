# PgInline

Native in-process PostgreSQL for .NET.

PgInline aims to embed the original PostgreSQL engine directly into a .NET process through a native C ABI, without a separate database server, Docker, or WebAssembly.

Regular .NET JIT execution is the default; Native AOT is an additional target. PgInline exposes its own API, not an ADO.NET provider.

**Status:** Experimental native PostgreSQL proof of concept. The default native build remains an ABI probe. The engine-enabled Linux x64 JIT smoke test has passed in CI. It requires a preinitialized database and supports only one engine lifetime per process.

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

## Native PostgreSQL experiment (Linux x64)

```csharp
namespace Example;

using PgInline = global::PgInline.PgInline;

internal static class Program
{
    private static void Main()
    {
        using var db = PgInline.Open("./data");
        db.Execute("CREATE TABLE test (id int)");
        db.Execute("INSERT INTO test VALUES (42)");
        var result = db.Query("SELECT * FROM test");
        Console.WriteLine(result.Rows[0][0]); // Expected: 42
    }
}
```

For top-level statements in the global namespace, use `PgInline.PgInline.Open("./data")` or a distinct type alias such as `using Engine = PgInline.PgInline;`.

Run the integration smoke test on an unprivileged Linux x64 system with .NET 10 SDK, CMake, a C compiler, zlib development headers, curl and tar:

```sh
bash scripts/smoke-linux-x64.sh
```

The script verifies the checksum of a pinned native PostgreSQL archive from pglite-rs, links it into a shared library, prepares a fresh database with upstream initdb, and runs the .NET JIT smoke test. SQL execution uses memory buffers through P/Invoke. No database server is started for the managed test. In-process creation of a fresh database, other platforms, Native AOT execution, extensions, and lifecycle safety remain unverified. See [native experiment](docs/native-poc.md).

## License and releases

PgInline's own code is licensed under the [MIT License](LICENSE). PostgreSQL and other third-party components remain subject to their own licenses. Native redistribution requires the corresponding license notices.

See [NuGet release workflow](docs/nuget-publishing.md) for Trusted Publishing setup. The current proof of concept is not a distributable native NuGet package yet.
