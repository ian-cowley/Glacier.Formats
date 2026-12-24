# Glacier.Formats (`v2.1.0`)

**Zero-allocation, Native AOT-compatible Apache Parquet (v1 & v2), Apache Arrow IPC, Compact Columnar IPC, FastLanes SIMD bit-unpacking, and hardware hashing for .NET 10+.**

`Glacier.Formats` eliminates managed reflection, serialization codegen, and unnecessary heap allocations from high-throughput analytical data pipelines while remaining 100% compatible with `v1.0.1` public APIs (`IsAotCompatible=true`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, `<EnableAotAnalyzer>true</EnableAotAnalyzer>`).

## Core Capabilities

- **Apache Parquet v1 & v2 (`Glacier.Formats.Parquet`)**:
  - **Encodings:** `PLAIN`, `RLE_DICTIONARY` / `PLAIN_DICTIONARY`, `DELTA_BINARY_PACKED`, `DELTA_LENGTH_BYTE_ARRAY`, `DELTA_BYTE_ARRAY`, `BYTE_STREAM_SPLIT`, and `RLE` booleans.
  - **Pages & Compression:** `DATA_PAGE_V1` and `DATA_PAGE_V2` (`ParquetPageVersion.V2`), `SNAPPY`, `ZSTD`, `LZ4_RAW`, `LZ4`, `GZIP`, and `BROTLI`.
  - **Nested Schemas & Pruning:** Dremel shredding/reconstruction for nested `Struct`, `List`, and `Map`; column projection (`ParquetReadOptions.Columns`); row-group min/max statistics, `ColumnIndex` / `OffsetIndex` page pruning, and 256-bit Split Block `ParquetBloomFilter` (`XxHash64` + AVX2 / ARM64 NEON `AdvSimd` probes) via composable `ParquetPredicate`.
- **Arrow Memory Model & IPC (`Glacier.Formats.Arrow`)**:
  - Zero-copy `ArrowRecordBatch`, `ArrowColumn`, `ArrowSchema` supporting `Struct`, `List`, `Map`, `FixedSizeBinary`, `Float16`, `LargeUtf8`, `LargeBinary`, `Decimal128`, and all primitive Arrow types.
  - **Compact Columnar IPC (v1 & v2):** `ArrowStreamWriter` / `ArrowStreamReader` with optional per-buffer `LZ4_FRAME` and `ZSTD` compression (`ArrowIpcOptions`).
  - **Standard Apache Arrow FlatBuffers IPC:** Zero-reflection `ApacheArrowIpcWriter` / `ApacheArrowIpcReader` supporting IPC streams, `ARROW1` random-access files, `DictionaryBatch`, nested schemas, and `LZ4_FRAME` / `ZSTD` `BodyCompression`.
- **SIMD Bit-Unpacking & Hashing (`Glacier.Formats.Encoding`, `Glacier.Formats.Hashing`)**:
  - `FastLanesBitUnpacker`: AVX2-accelerated `Unpack16` (`1..32`-bit) and `Unpack8Lanes64` (`1..64`-bit); `VectorizedBitUnpacker` and `ByteStreamSplitCodec` with AVX-512F, AVX2, and ARM64 NEON (`AdvSimd`) paths.
  - `Crc32c` (hardware SSE4.2 / ARM `CRC32` intrinsics) and `XxHash64` (Parquet Split Block Bloom Filter XXH64).

---

## Quickstart

```csharp
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;

var schema = new ArrowSchema([
    new ArrowField("id", ArrowType.Int32, isNullable: false),
    new ArrowField("score", ArrowType.Double, isNullable: false)
]);

int[] ids = [1, 2, 3, 4];
double[] scores = [98.5, 87.25, 91.0, 99.75];

var batch = new ArrowRecordBatch(schema, ids.Length, [
    new ArrowColumn(schema.GetField(0), ids.Length, 0, default, default, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
    new ArrowColumn(schema.GetField(1), scores.Length, 0, default, default, MemoryMarshal.AsBytes(scores.AsSpan()).ToArray())
]);

// 1. Write Parquet v2 with Zstd + DeltaBinaryPacked + ByteStreamSplit + PageIndex + Bloom Filter
byte[] parquetBytes = ParquetWriter.WriteToBytes(batch, new ParquetWriteOptions
{
    Codec = CompressionCodec.Zstd,
    PageVersion = ParquetPageVersion.V2,
    Encoding = ParquetColumnEncodingStrategy.DeltaBinaryPacked,
    ColumnEncodings = new Dictionary<string, ParquetColumnEncodingStrategy>
    {
        ["score"] = ParquetColumnEncodingStrategy.ByteStreamSplit
    },
    WritePageIndex = true,
    WriteBloomFilters = true
});

// 2. Column-projected, predicate-pruned read
ArrowRecordBatch filtered = ParquetReader.ReadBytes(parquetBytes, new ParquetReadOptions
{
    Columns = ["id", "score"],
    Predicate = ParquetPredicate.Eq("id", ParquetValue.FromInt32(3))
});

// 3. Standard Apache Arrow ARROW1 file round-trip with Zstd BodyCompression
byte[] arrowFile = ApacheArrowIpcWriter.WriteFileToBytes(
    schema, [batch], new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Zstd });
IReadOnlyList<ArrowRecordBatch> decoded = ApacheArrowIpcReader.ReadBytes(arrowFile);
```

---

## Benchmarks (`.NET 10.0.16`, `AMD Ryzen AI 9 HX 370`, `AVX2` + `AVX-512F`)

| Operation | Mean Latency | Allocated |
| :--- | :--- | :--- |
| `ParquetWriter` (`Snappy`, 100k rows) | `2.380 ms` | `3,625,521 B` |
| `ParquetReader` (`Snappy`, 100k rows) | `0.774 ms` | `1,204,371 B` |
| `ParquetWriter` (`Zstd`, V2 + `DELTA_BINARY_PACKED`, 100k rows) | `7.418 ms` | `450,554 B` |
| `ParquetReader` (`Zstd`, V2 + `DELTA_BINARY_PACKED`, 100k rows) | `2.747 ms` | `1,205,418 B` |
| `ParquetReader` (`LZ4_RAW`, V2, 100k rows) | `0.966 ms` | `1,205,058 B` |
| `ByteStreamSplitCodec.Decode` (100k `Double`) | `0.028 ms` | `0 B` |
| `FastLanesBitUnpacker.Unpack16` (21-bit, 1M values) | `0.394 ms` | `0 B` |
| `FastLanesBitUnpacker.Unpack8Lanes64` (45-bit, 1M values) | `0.866 ms` | `0 B` |
| `Crc32c.Compute` (1 MiB) | `0.093 ms` | `0 B` |
| `XxHash64.Compute` (1 MiB) | `0.063 ms` | `0 B` |
| `ParquetBloomFilter.MightContainInt32` | `475.57 ns` | `0 B` |
| `SnappyCodec.Compress` / `Decompress` (1 MiB) | `0.064 ms` / `0.256 ms` | `0 B` |
| `ArrowStreamWriter` / `Reader` (Compact IPC v1, 100k rows) | `0.027 ms` / `0.131 ms` | `40 B` / `1,200,950 B` |
| `ApacheArrowIpcWriter` / `Reader` (`ARROW1` `Zstd`, 100k rows) | `10.858 ms` / `3.043 ms` | `1,134,034 B` / `1,566,522 B` |

### Apple Silicon M6 ARM64 NEON (`.NET 10.0.16`, `macOS 27.3.0`, `AdvSimd`)

| Operation | Shape / Scope | Median Latency | Throughput |
| :--- | :--- | ---: | ---: |
| `ParquetBloomFilter` (`parquet_bloom_filter_check`) | `100K` lookups | `0.1022 ms` | **978.95 M checks/s** |
| `VectorizedBitUnpacker` (`bit_unpack_8bit` / `16bit` / `4bit`) | `N = 1,048,576` | `0.0509` / `0.0541` / `0.1490 ms` | **82.40 / 77.53 / 28.15 GB/s** (out) |
| `ByteStreamSplitCodec` (`encode_f32` / `decode_f32`) | `4 MiB` FP32 | `0.0885` / `0.0690 ms` | **47.42 / 60.79 GB/s** |

---

## Documentation

- [Getting Started Tutorial](docs/tutorials/01_getting_started.md)
- [Architecture Overview](docs/architecture.md)
- [API & Usage Manual](docs/manual.md)
- [Performance Benchmarks](docs/benchmarks.md)
- [v2.0.0 Upgrade Plan](docs/V2_UPGRADE_PLAN.md)
- [Changelog](CHANGELOG.md)
