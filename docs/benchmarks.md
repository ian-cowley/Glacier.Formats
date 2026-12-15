# Performance Benchmarks (`v2.0.0`)

All measurements below were collected on **Windows 11**, **AMD Ryzen AI 9 HX 370** (`.NET 10.0.16`, `X64`, `AVX2=True`, `AVX512F=True`) using `benchmarks/Glacier.Formats.Benchmarks` (`--standalone`, `Release` configuration, `100,000` rows of `(Int32, Double)` for columnar operations and `1 MiB` / `1,000,000` values for kernel benchmarks).

## Measured Throughput & Allocations

| Operation | Mean Latency | Allocated / Op |
| :--- | :--- | :--- |
| `ParquetWriter` (`Snappy`, 100k rows) | `2.380 ms` | `3,625,521 B` |
| `ParquetReader` (`Snappy`, 100k rows) | `0.774 ms` | `1,204,371 B` |
| `ParquetWriter` (`Zstd`, `DATA_PAGE_V2` + `DELTA_BINARY_PACKED`, 100k rows) | `7.418 ms` | `450,554 B` |
| `ParquetReader` (`Zstd`, `DATA_PAGE_V2` + `DELTA_BINARY_PACKED`, 100k rows) | `2.747 ms` | `1,205,418 B` |
| `ParquetReader` (`LZ4_RAW`, `DATA_PAGE_V2`, 100k rows) | `0.966 ms` | `1,205,058 B` |
| `ByteStreamSplitCodec.Decode` (100k `Double`) | `0.028 ms` | `0 B` |
| `FastLanesBitUnpacker.Unpack16` (21-bit, 1M values) | `0.394 ms` | `0 B` |
| `FastLanesBitUnpacker.Unpack8Lanes64` (45-bit, 1M values) | `0.866 ms` | `0 B` |
| `Crc32c.Compute` (1 MiB payload) | `0.093 ms` | `0 B` |
| `XxHash64.Compute` (1 MiB payload) | `0.063 ms` | `0 B` |
| `ParquetBloomFilter.MightContainInt32` (100k capacity) | `475.57 ns` | `0 B` |
| `SnappyCodec.Compress` (1 MiB payload) | `0.064 ms` | `0 B` |
| `SnappyCodec.Decompress` (1 MiB payload) | `0.256 ms` | `0 B` |
| `ArrowStreamWriter` (Compact IPC v1, 100k rows) | `0.027 ms` | `40 B` |
| `ArrowStreamReader` (Compact IPC v1, 100k rows) | `0.131 ms` | `1,200,950 B` |
| `ArrowStreamWriter` (Compact IPC v2 `LZ4_FRAME`, 100k rows) | `1.295 ms` | `265 B` |
| `ApacheArrowIpcWriter` (`ARROW1` `ZSTD`, 100k rows, `365,178 B` file) | `10.858 ms` | `1,134,034 B` |
| `ApacheArrowIpcReader` (`ARROW1` `ZSTD`, 100k rows) | `3.043 ms` | `1,566,522 B` |

## Design Highlights

- **Zero-Allocation Kernel Paths:** `FastLanesBitUnpacker`, `ByteStreamSplitCodec`, `Crc32c`, `XxHash64`, `ParquetBloomFilter`, and `SnappyCodec` execute with `0 B` heap allocation on hot loops.
- **Hardware-Accelerated Unpacking & Hashing:** AVX2 and AVX-512F intrinsics accelerate 1–32-bit and 1–64-bit bit-unpacking as well as 256-bit Split Block Bloom Filter probes, while SSE4.2 / ARM `CRC32` hardware instructions accelerate `Crc32c`.
- **Reproducing:**
  ```powershell
  dotnet run --project benchmarks/Glacier.Formats.Benchmarks/Glacier.Formats.Benchmarks.csproj -c Release -p:NuGetAudit=false -- --standalone
  ```
  Or run the full `BenchmarkDotNet` harness:
  ```powershell
  dotnet run --project benchmarks/Glacier.Formats.Benchmarks/Glacier.Formats.Benchmarks.csproj -c Release -p:NuGetAudit=false -- --filter *
  ```
