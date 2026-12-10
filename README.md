![Glacier.Formats Banner](assets/banner.jpg)

# Glacier.Formats

[![NuGet CI](https://github.com/ian-cowley/Glacier.Formats/actions/workflows/publish-nuget.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Formats/actions/workflows/publish-nuget.yml)
![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)
![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)
![NativeAOT](https://img.shields.io/badge/NativeAOT-Compatible-brightgreen.svg)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Formats` is a zero-dependency columnar serialization and encoding library for .NET 10+. It provides Parquet v1 reading and writing with pure C# Snappy compression, Glacier Compact Columnar IPC v1 streaming, SIMD FastLanes bit-unpacking, and hardware-accelerated CRC-32C checksums.

---

## Install

```bash
dotnet add package Glacier.Formats
```

Or build and test from source:

```bash
git clone https://github.com/ian-cowley/Glacier.Formats.git
cd Glacier.Formats
dotnet test Glacier.Formats.slnx -c Release
```

---

## Quick Start

Serialize a columnar batch to Parquet v1 with Snappy compression, read it back, and compute a hardware CRC-32C checksum:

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

Stream batches over Glacier Compact Columnar IPC v1:

```csharp
using var ms = new MemoryStream();
using (var writer = new ArrowStreamWriter(ms, leaveOpen: true))
{
    writer.WriteSchema(schema);
    writer.WriteRecordBatch(batch);
}

ms.Position = 0;
using var reader = new ArrowStreamReader(ms);
ArrowSchema loadedSchema = reader.ReadSchema();
```

---

## What You Can Do

- **Parquet v1 Reader & Writer (`Glacier.Formats.Parquet`):** Read and write single or multi-row-group Parquet files (`PAR1` header/footer) using pure C# Thrift Compact Protocol metadata, `PLAIN` value encoding, RLE/bit-packed definition levels for nullable columns, and `SnappyCodec`.
- **Glacier Compact Columnar IPC v1 (`Glacier.Formats.Arrow`):** Stream zero-heap-allocation `ArrowRecordBatch` frames (`8`-byte continuation prefix, `16`-byte message header, `36`-byte `ArrowColumnDescriptor`). Note that this compact wire format is specific to Glacier and is **not** wire-compatible with Apache Arrow FlatBuffers IPC.
- **FastLanes SIMD Bit-Unpacking (`Glacier.Formats.Encoding`):** Unpack `1..32`-bit packed 16-lane vectors (`Unpack16`) and 64-bit 8-lane vectors using AVX-512, AVX2, or scalar paths via `FastLanesBitUnpacker`.
- **Hardware CRC-32C (`Glacier.Formats.Hashing`):** Compute Castagnoli (`0x82F63B78`) checksums with `Crc32c.Compute` / `Crc32c.Update` using x86 SSE4.2 (`Sse42.X64`), ARM64 CRC32C, or lookup-table fallback.

---

## Platform & Compatibility

- **Runtime:** .NET 10 (`net10.0`), zero NuGet dependencies, Native AOT compatible (`IsAotCompatible=true`).
- **SIMD & Hardware Paths:** AVX-512F and AVX2 for FastLanes bit-unpacking; x86 SSE4.2 and ARM64 `Crc32` intrinsics for `Crc32c`.
- **Cross-Platform:** Tested on Windows and Linux x64 in GitHub Actions CI.

---

## Documentation

- [User Manual](docs/manual.md) — API reference for Parquet v1, Glacier IPC v1, `SnappyCodec`, `FastLanesBitUnpacker`, and `Crc32c`
- [Architecture](docs/architecture.md) — Wire framing layouts, Parquet Thrift/RLE pipeline, and SIMD unpacking dispatch
- [Changelog](CHANGELOG.md) — Release history

---

## License & Credits

Licensed under the MIT License.

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
