# Native component

This directory contains a minimal shared library and a versioned C ABI boundary. It does not contain PostgreSQL yet.

Evaluate the native portions of [pglite-bindings](https://github.com/electric-sql/pglite-bindings), [postgres-pglite](https://github.com/electric-sql/postgres-pglite), and [pglite-rs](https://github.com/Midwess/pglite-rs) before choosing an upstream revision and build strategy. Do not introduce a Rust or JavaScript runtime dependency. Preserve upstream license and copyright notices.

The CMake target currently builds the ABI probe only; integrating PostgreSQL may require a separate upstream build system and platform-specific linker configuration.
