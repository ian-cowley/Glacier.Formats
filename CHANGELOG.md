# Changelog

All notable changes to **Glacier.Formats** will be documented in this file.

## Unreleased (2026-12-29)

### Changed
- Migrated `Glacier.Formats.Tests` bidirectional interop tests (`V2UpgradeTests.cs`) from `Parquet.Net 5.6.1` to `Parquet.Net 6.1.0` (`PR #47`, closes `#46`, `1cfb114`). No change to the `Glacier.Formats 2.1.0` runtime library or public API.

## v2.1.0 (2026-12-21)

### Added
- Added ARM64 NEON (`AdvSimd`) SIMD hot paths in `ParquetBloomFilter`, `VectorizedBitUnpacker`, and `ByteStreamSplitCodec`, with Apple M6 parity tests (`Arm64NeonParityTests.cs`).

### Fixed
- Rejected negative Parquet schema `NumChildren` values (both root and struct elements) with `InvalidDataException` in `ParquetSchemaTree` and capped pre-allocated list capacities to remaining schema elements, unblocking SharpFuzz/libFuzzer (`FuzzCorpusRegressionTests.cs`).

### Benchmarks (Apple M6, `.NET 10.0.16`, `macOS 27.3.0`)
- `parquet_bloom_filter_check` (`100K` lookups): `0.1031 ms` median (`969.93 M checks/s`).
- `bit_unpack_4bit` / `8bit` / `16bit` (`N=1,048,576`): `28.13` / `82.32` / `81.84 GB/s` output.
- `byte_stream_split_encode_f32` / `decode_f32` (`4 MiB`): `40.68` / `61.95 GB/s`.

## v2.0.0 — Modern Parquet, Apache Arrow IPC, 64-bit SIMD & Native AOT

### Added
- **Parquet Encodings & Compression**:
  - Added full read/write support for `RLE_DICTIONARY` / `PLAIN_DICTIONARY` (`ParquetDictionaryCodec`), `DELTA_BINARY_PACKED` (`DeltaBinaryPackedCodec`), `DELTA_LENGTH_BYTE_ARRAY`, `DELTA_BYTE_ARRAY` (`DeltaByteArrayCodec`), `BYTE_STREAM_SPLIT` (`ByteStreamSplitCodec`, `ParquetEncoding.ByteStreamSplit`), and `RLE` boolean encoding alongside `PLAIN`.
  - Added `DATA_PAGE_V2` (`ParquetPageVersion.V2`, `DataPageHeaderV2`) support with uncompressed repetition/definition levels and selective per-page value compression.
  - Added `ZSTD` (`ZstdSharp.Port`), `LZ4_RAW` (`CompressionCodec.Lz4Raw`), `LZ4` (Hadoop framed + raw fallback), `GZIP`, and `BROTLI` decompression/compression alongside `SNAPPY`.
- **Parquet Nested Schemas, Page Index, Predicate Pushdown & Bloom Filters**:
  - Added nested `Struct`, `List`, and `Map` schema mapping and Dremel repetition/definition level shredding and reconstruction (`ParquetSchemaTree`, `DremelCodec`).
  - Added `ParquetWriteOptions` (`PageVersion`, `Encoding`, `ColumnEncodings`, `MaxPageRows`, `RowGroupSize`, `WriteStatistics`, `WritePageIndex`, `WriteBloomFilters`, `BloomFilterFpp`, `ZstdCompressionLevel`) and `ParquetReadOptions` (`Columns` projection, `Predicate`, `UsePageIndex`, `UseBloomFilters`).
  - Added `ParquetReader.InspectMetadata`, `ReadColumnIndex`, `ReadOffsetIndex`, `ReadBloomFilter`, composable `ParquetPredicate` / `ParquetValue` pushdown AST, `ColumnIndex` / `OffsetIndex` page pruning, and Split Block `ParquetBloomFilter` (256-bit blocks, XxHash64, AVX2 `Avx.TestC` probe/insert + scalar fallback).
  - Extended Thrift Compact Protocol metadata (`ParquetStatistics`, `ParquetLogicalType`, `ColumnIndex`, `OffsetIndex`, `PageLocation`, `BoundaryOrder`, `BloomFilterHeader`, `SortingColumn`, `PageEncodingStats`, `ParquetKeyValue`).
- **Apache Arrow IPC & Compact IPC v2**:
  - Added standard Apache Arrow FlatBuffers IPC Stream and `ARROW1` random-access File reader/writer (`ApacheArrowIpcWriter`, `ApacheArrowIpcReader`, `ArrowFlatBuffers`) with `DictionaryBatch`, `LZ4_FRAME` / `ZSTD` `BodyCompression`, and nested `Struct`/`List`/`Map`/`FixedSizeBinary`/`Float16`/`LargeUtf8`/`LargeBinary` types.
  - Added Compact IPC v2 per-buffer `LZ4_FRAME` and `ZSTD` compression (`ArrowIpcOptions`, `ArrowIpcCompressionCodec`) to `ArrowStreamWriter`/`ArrowStreamReader`, preserving v1 wire compatibility.
- **64-bit SIMD Bit-Unpacking & Hashing**:
  - Added 64-bit `FastLanesBitUnpacker.Unpack8Lanes64` (`Unpack8_64_Vector256` AVX2 across 1..64-bit widths) and AVX2 `Unpack16_Vector256` across 17..32-bit widths, plus `Avx512F` paths in `VectorizedBitUnpacker` (`Unpack64`, `UnpackGeneric64`).
  - Added `Glacier.Formats.Hashing.XxHash64` (`Compute`, `ComputeInt32`, `ComputeInt64`, `ComputeFloat`, `ComputeDouble`).
- **Native AOT & Tooling**:
  - Enabled `<IsAotCompatible>true</IsAotCompatible>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, and `<EnableAotAnalyzer>true</EnableAotAnalyzer>` with zero `System.Reflection` across `src/`.
  - Added `Glacier.Formats.Benchmarks` and expanded `V2UpgradeTests` (including bidirectional interop with `Parquet.Net 5.6.1` and `Apache.Arrow 22.1.0`).

### Changed
- **100% Backward Compatibility**: All `v1.0.1` public APIs (`ParquetReader.ReadStream`/`ReadBytes`/`ReadFile`, `ParquetWriter.WriteStream`/`WriteToBytes`/`WriteFile`, `ArrowStreamWriter`/`Reader`, `ArrowRecordBatch`, `ArrowField`, `FastLanesBitUnpacker`, `Crc32c`) preserve their exact `v1.0.1` signatures and wire defaults.

## v1.0.1 — Initial Zero-Allocation Columnar Foundation

### Added
- **Parquet**: Pure C# zero-reflection `ParquetReader`, `ParquetWriter`, `ThriftCompactReader`/`Writer`, and `SnappyCodec` (zero-alloc span-based compressor & decompressor).
- **Arrow IPC**: Zero-allocation `ArrowRecordBatch`, `ArrowColumn`, `ArrowSchema`, `ArrowStreamWriter`, and `ArrowStreamReader`.
- **SIMD**: `FastLanesBitUnpacker` (1–32 bit AVX2 SIMD unpacking) and `Crc32c` (hardware-accelerated `CRC32` x86/ARM intrinsics).
- **Diagnostics & Packaging**: `Glacier.Formats.Demo`, BenchmarkDotNet suite, XML docs, and Native AOT compatibility (`IsAotCompatible=true`).
