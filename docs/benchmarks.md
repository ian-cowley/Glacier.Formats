# Glacier.Formats Benchmarks

All measurements below come from direct `Release` executions on this workstation (no extrapolated or simulated numbers).

## Hardware & Runtime Environment

- **CPU:** AMD Ryzen AI 9 HX 370 w/ Radeon 890M (12 physical cores, 24 logical threads, AVX-512)
- **Memory & OS:** 31 GB RAM, Windows 11 (`10.0.26300.0`)
- **Runtime:** `.NET 10.0.16` (`.NET SDK 11.0.101`, `Release`, `TieredPGO=true`, `ServerGarbageCollection=true`)

## Measured Codec & Format Throughput

Measured across 15–100 iterations after JIT warmup (`100,000`-row `Int32` + `Double` `ArrowRecordBatch` for Parquet/IPC; `1 MB` repeating byte buffer for `SnappyCodec` and `Crc32c`; `1,000,000` 5-bit packed integers for `FastLanesBitUnpacker`):

| Operation | Workload | Mean Latency | Throughput / Size | Mean Allocated |
| :--- | :--- | ---: | :--- | ---: |
| `ParquetWriter.WriteToBytes` (`Snappy`) | 100k rows (`Int32`, `Double`) | `1.922 ms` | `785,905 B` output | `1,988,797 B` |
| `ParquetReader.ReadBytes` (`Snappy`) | 100k rows (`Int32`, `Double`) | `1.802 ms` | `55.5 M rows/s` | `1,202,864 B` |
| `ArrowStreamWriter` (Compact IPC v1) | 100k rows (`Int32`, `Double`) | `0.165 ms` | `1,200,144 B` wire | `1,200,328 B` |
| `ArrowStreamReader` (Compact IPC v1) | 100k rows (`Int32`, `Double`) | `0.183 ms` | `546.4 M rows/s` | `1,200,769 B` |
| `SnappyCodec.Compress` | `1 MB` repeating payload | `0.051 ms` | `19,522.4 MB/s` | `~0 B` |
| `SnappyCodec.Decompress` | `1 MB` compressed payload | `0.087 ms` | `11,490.3 MB/s` | `~0 B` |
| `Crc32c.Compute` | `1 MB` contiguous span | `0.0906 ms` | `11,035.8 MB/s` | **`0 B`** |
| `FastLanesBitUnpacker.Unpack16` | `1,000,000` 5-bit values | `0.676 ms` | `1.48 B vals/s` | `~0 B` |

Ecosystem suite runs on the same hardware (`Glacier.Storage.Benchmarks --run-direct` and `ECOSYSTEM_BENCHMARK_REPORT.md` on `.NET 10.0.15`) also measured:

- `VectorizedBitUnpacker.Unpack` (AVX2, `1,000,000` values): `0.038 ms` at 4-bit (`26.04 B vals/s`) and `0.042 ms` at 8-bit (`23.75 B vals/s`)
- `VectorizedBitUnpacker.Unpack` (4-bit, `100,000,000` values): `16 ms` (`6,008.6 M vals/s`)

## Reproduce Locally

Verify the sample round-trip and full test suite in `Release`:

```bash
dotnet run --project samples/Glacier.Formats.Demo/Glacier.Formats.Demo.csproj -c Release
dotnet test Glacier.Formats.slnx -c Release
```
