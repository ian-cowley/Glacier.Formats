# Performance Benchmarks (`v2.1.0`)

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

## Apple Silicon M6 ARM64 NEON (`AdvSimd`, `v2.1.0`)

Measured in `Release` (`5` warmup / `40` timed iterations, `.NET 10.0.16` `Arm64`, `macOS 27.3.0`, `Apple M6` 12C, `32 GiB` UMA):

| Benchmark | Shape | Median (ms) | Mean (ms) | p95 (ms) | Primary Throughput | Secondary |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| `parquet_bloom_filter_check` | `100K lookups` | `0.1022` | `0.1033` | `0.1075` | **978.95 M checks/s** | `0.10 ms` |
| `bit_unpack_8bit` | `N=1048576` | `0.0509` | `0.0508` | `0.0527` | **82.40 GB/s (out)** | `20.60 GB/s (in)` |
| `bit_unpack_16bit` | `N=1048576` | `0.0541` | `0.0546` | `0.0552` | **77.53 GB/s (out)** | `38.76 GB/s (in)` |
| `bit_unpack_4bit` | `N=1048576` | `0.1490` | `0.1504` | `0.1555` | **28.15 GB/s (out)** | `3.52 GB/s (in)` |
| `byte_stream_split_encode_f32` | `4 MiB` | `0.0885` | `0.0896` | `0.0952` | **47.42 GB/s** | — |
| `byte_stream_split_decode_f32` | `4 MiB` | `0.0690` | `0.0694` | `0.0735` | **60.79 GB/s** | — |

## Design Highlights

- **Zero-Allocation Kernel Paths:** `FastLanesBitUnpacker`, `ByteStreamSplitCodec`, `Crc32c`, `XxHash64`, `ParquetBloomFilter`, and `SnappyCodec` execute with `0 B` heap allocation on hot loops.
- **Hardware-Accelerated Unpacking & Hashing:** AVX2, AVX-512F, and ARM64 NEON (`AdvSimd`) intrinsics accelerate bit-unpacking, `ByteStreamSplitCodec` FP32 transpose, and 256-bit Split Block Bloom Filter probes, while SSE4.2 / ARM `CRC32` hardware instructions accelerate `Crc32c`.
- **Reproducing:**
  ```powershell
  dotnet run --project benchmarks/Glacier.Formats.Benchmarks/Glacier.Formats.Benchmarks.csproj -c Release -p:NuGetAudit=false -- --standalone
  ```
  Or run the full `BenchmarkDotNet` harness:
  ```powershell
  dotnet run --project benchmarks/Glacier.Formats.Benchmarks/Glacier.Formats.Benchmarks.csproj -c Release -p:NuGetAudit=false -- --filter *
  ```
