![Glacier.Formats Banner](assets/banner.jpg)

# Glacier.Formats

[![NuGet CI](https://github.com/ian-cowley/Glacier.Formats/actions/workflows/publish-nuget.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Formats/actions/workflows/publish-nuget.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Formats` gives .NET 10+ applications a pure C# reader and writer for Parquet v1 files, Snappy compression, compact columnar IPC streaming, FastLanes SIMD bit-unpacking, and hardware CRC-32C checksums—all with zero external NuGet or native C++ dependencies.

Every codec operates directly over contiguous spans and pooled scratch buffers (`stackalloc` for metadata under `1 KB`), implements Thrift Compact Protocol parsing without code-generated runtimes, and compiles cleanly under Native AOT (`IsAotCompatible=true`).

![Glacier.Formats Overview](assets/overview.jpg)

## Quick Start

Install from NuGet:

```bash
dotnet add package Glacier.Formats
```

Write a columnar `ArrowRecordBatch` to Parquet v1 with Snappy compression, read it back, and verify its Castagnoli CRC-32C checksum:

```csharp
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Hashing;
using Glacier.Formats.Parquet;

var field = new ArrowField("id", ArrowType.Int32, isNullable: false);
var schema = new ArrowSchema([field]);

int[] ids = [10, 20, 30, 40];
byte[] idBytes = MemoryMarshal.AsBytes(ids.AsSpan()).ToArray();

var col = new ArrowColumn(field, ids.Length, nullCount: 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, idBytes);
var batch = new ArrowRecordBatch(schema, ids.Length, [col]);

byte[] parquetBytes = ParquetWriter.WriteToBytes(batch, CompressionCodec.Snappy);
ArrowRecordBatch decoded = ParquetReader.ReadBytes(parquetBytes);

uint checksum = Crc32c.Compute(parquetBytes);
Console.WriteLine($"Read {decoded.RowCount} rows, CRC-32C = 0x{checksum:X8}");
```

## Key Capabilities

| Subsystem | What It Provides | Mechanics & Hardware Paths |
| :--- | :--- | :--- |
| **Parquet v1 (`Glacier.Formats.Parquet`)** | Single and multi-row-group `ParquetReader` / `ParquetWriter` | Pure C# Thrift Compact Protocol, `PLAIN` encoding, RLE definition levels, `SnappyCodec` |
| **Compact Columnar IPC v1 (`Glacier.Formats.Arrow`)** | `ArrowStreamWriter` / `ArrowStreamReader` over `Stream` or `IBufferWriter<byte>` | 8B prefix + 16B header + 36B column descriptors (Glacier-specific wire layout, not FlatBuffers) |
| **Bit-Unpacking (`Glacier.Formats.Encoding`)** | `FastLanesBitUnpacker` for 16-lane 32-bit and 8-lane 64-bit packed integers | AVX-512F, AVX2 (`<= 16`-bit), direct cast (`32`-bit), and scalar fallback |
| **Checksums (`Glacier.Formats.Hashing`)** | Castagnoli `Crc32c.Compute` and incremental `Crc32c.Update` (`0x82F63B78`) | x86 SSE4.2 (`Sse42.X64`), ARM64 `Crc32` intrinsics, and lookup fallback |

## Benchmarks

Measured in `Release` on Windows 11 (`.NET 10.0.16`, AMD Ryzen AI 9 HX 370):

| Operation | Workload | Mean Latency | Notes |
| :--- | :--- | ---: | :--- |
| `ParquetWriter.WriteToBytes` / `ParquetReader.ReadBytes` | 100k rows (`Snappy`) | `1.922 ms` / `1.802 ms` | `785,905 B` output |
| `ArrowStreamWriter` / `ArrowStreamReader` (IPC v1) | 100k rows (`Int32`, `Double`) | `0.165 ms` / `0.183 ms` | `1,200,144 B` wire |
| `SnappyCodec.Compress` / `Decompress` | `1 MB` payload | `0.051 ms` / `0.087 ms` | `19.5 GB/s` / `11.5 GB/s` |
| `Crc32c.Compute` / `FastLanesBitUnpacker.Unpack16` | `1 MB` / `1M` 5-bit vals | `0.0906 ms` / `0.676 ms` | `0 B` alloc on `Crc32c` |

See [Benchmarks](docs/benchmarks.md) for hardware specs and ecosystem AVX2 numbers.

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — serialize Parquet batches, stream Compact IPC v1, and unpack bitstreams
- [User Manual](docs/manual.md) — full API reference for Parquet v1, Glacier IPC v1, `SnappyCodec`, `FastLanesBitUnpacker`, and `Crc32c`
- [Architecture](docs/architecture.md) — framing byte layouts, Parquet Thrift/RLE pipeline, and SIMD dispatch
- [Benchmarks](docs/benchmarks.md), [Changelog](CHANGELOG.md), and [Sample Demo](samples/Glacier.Formats.Demo/Glacier.Formats.Demo.csproj) — measured throughput, release notes, and runnable round-trip example

## Part of the Glacier Ecosystem

`Glacier.Formats` is the Tier 0 serialization layer shared across the [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem):

- [Glacier.Polaris](https://github.com/ian-cowley/Glacier.Polaris) — columnar DataFrame engine using `Glacier.Formats` for Parquet and IPC I/O
- [Glacier.Storage](https://github.com/ian-cowley/Glacier.Storage) — embedded transactional storage kernel exporting directly to Arrow IPC and Parquet
- [Glacier.Sql](https://github.com/ian-cowley/Glacier.Sql) — embedded T-SQL database persisting checkpointed tables as `.ipc` files
- [Glacier.Data](https://github.com/ian-cowley/Glacier.Data) — training data loaders streaming Arrow IPC and Parquet datasets

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · [MIT License](LICENSE)  
Developed with Antigravity (Google DeepMind) and Claude.

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
