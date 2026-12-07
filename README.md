# PgInline

Native in-process PostgreSQL for .NET.

PgInline aims to embed the original PostgreSQL engine directly into a .NET process through a native C ABI, without a separate database server, Docker, or WebAssembly.

Target platforms: Windows, Linux, and macOS. Regular .NET JIT execution is the default; Native AOT is an additional target. PgInline will expose its own API, not an ADO.NET provider.

**Status:** Initial development. PostgreSQL integration and platform support are not implemented or validated yet.
