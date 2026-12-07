# PgInline

Native in-process PostgreSQL for .NET.

PgInline aims to embed the original PostgreSQL engine directly into a .NET process through a native C ABI, without a separate database server, Docker, or WebAssembly.

Regular .NET JIT execution is the default; Native AOT is an additional target. PgInline exposes its own API, not an ADO.NET provider.

**Status:** Experimental native PostgreSQL proof of concept. The default native build remains an ABI probe. The original Linux x64 JIT PoC passed in CI; the default baseline now builds the pinned native source. It requires a preinitialized database and supports only one engine lifetime per process.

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

Run the integration smoke test on an unprivileged Linux x64 system with .NET 10 SDK and the build/test dependencies in [native source build](docs/native-source-build.md):

```sh
bash scripts/smoke-linux-x64.sh
```

The script compiles pinned PostgreSQL and embedding patches from source, links `libpginline.so`, prepares a fresh database with upstream initdb, and runs two .NET JIT hosts to check SQL, PID, persistence and host-state diagnostics. Linux process tracing checks that no child process is created during SQL execution. In-process creation of a fresh DB, other platforms, Native AOT, extensions and lifecycle safety remain future work. See [native source build](docs/native-source-build.md), [provider contract](docs/provider-contract.md), [parity matrix](docs/parity-matrix.json) and [host-state audit](docs/host-state-audit.md).

## License and releases

PgInline's own code is licensed under the [MIT License](LICENSE). PostgreSQL and other third-party components remain subject to their own licenses. Native redistribution requires the corresponding license notices.

See [NuGet release workflow](docs/nuget-publishing.md) for Trusted Publishing setup. The current proof of concept is not a distributable native NuGet package yet.

For the 0.1.1 native boundary and Linux host-isolation contract, see [Native ABI v2](docs/native-abi.md).
