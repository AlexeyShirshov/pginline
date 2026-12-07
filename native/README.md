# Native component

This directory contains a minimal shared library and a versioned C ABI boundary. The default build contains only the ABI probe. The optional Linux experiment links a pinned upstream PostgreSQL archive.

Evaluate the native portions of [pglite-bindings](https://github.com/electric-sql/pglite-bindings), [postgres-pglite](https://github.com/electric-sql/postgres-pglite), and [pglite-rs](https://github.com/Midwess/pglite-rs) before choosing an upstream revision and build strategy. Do not introduce a Rust or JavaScript runtime dependency. Preserve upstream license and copyright notices.

Set CMake's PGINLINE_ENGINE_ARCHIVE to a position-independent libpglite.a to enable the experimental native bridge. See ../docs/native-poc.md. Building and packaging the native engine from source across all target platforms remains future work.
