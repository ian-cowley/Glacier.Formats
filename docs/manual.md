# API & Usage Manual (`v2.1.0`)

`Glacier.Formats` organizes zero-allocation columnar serialization and SIMD primitives across five public namespaces:
1. `Glacier.Formats.Parquet`
2. `Glacier.Formats.Parquet.Encodings`
3. `Glacier.Formats.Arrow`
4. `Glacier.Formats.Encoding`
5. `Glacier.Formats.Hashing`

---

## 1. Apache Parquet v1 & v2 (`Glacier.Formats.Parquet` & `Glacier.Formats.Parquet.Encodings`)

### Core Classes & Options
- **`ParquetWriter`**:
  - `v1.0.1` overloads: `WriteFile(string, ArrowRecordBatch, CompressionCodec)`, `WriteToBytes(ArrowRecordBatch, CompressionCodec)`, `WriteStream(Stream, IReadOnlyList<ArrowRecordBatch>, CompressionCodec, bool)`.
  - `v2.0.0` overloads: accept `ParquetWriteOptions` (`WriteFile(..., ParquetWriteOptions)`, `WriteToBytes(..., ParquetWriteOptions)`, `WriteStream(..., IReadOnlyList<ArrowRecordBatch>, ParquetWriteOptions, bool)`).
- **`ParquetWriteOptions`**:
  - `Codec`: `Uncompressed`, `Snappy` (default), `Gzip`, `Brotli`, `Lz4`, `Lz4Raw`, `Zstd`.
  - `PageVersion`: `ParquetPageVersion.V1` (default) or `ParquetPageVersion.V2` (`DATA_PAGE_V2` with uncompressed levels and per-page selective compression).
  - `Encoding`: `ParquetColumnEncodingStrategy` (`Auto`, `Plain`, `Dictionary`, `DeltaBinaryPacked`, `DeltaByteArray`, `DeltaLengthByteArray`, `ByteStreamSplit`).
  - `ColumnEncodings`: `IDictionary<string, ParquetColumnEncodingStrategy>?` for per-column overrides.
  - `MaxPageRows` / `RowGroupSize`: multi-page and multi-row-group splitting (`0` keeps batch boundaries).
  - `WriteStatistics` (default `true`), `WritePageIndex` (default `true`), `WriteBloomFilters` (default `false`), `BloomFilterFpp` (default `0.01`), `ZstdCompressionLevel` (default `3`), `CreatedBy` (default `"Glacier.Formats 2.0"`).
- **`ParquetReader`**:
  - `v1.0.1` overloads: `ReadFile(string)`, `ReadBytes(ReadOnlyMemory<byte>)`, `ReadStream(Stream)`.
  - `v2.0.0` overloads: `ReadFile(string, ParquetReadOptions?)`, `ReadBytes(ReadOnlyMemory<byte>, ParquetReadOptions?)`, `ReadStream(Stream, ParquetReadOptions?)`.
  - Inspection & index helpers: `InspectMetadata(string | Stream)`, `ReadColumnIndex(Stream, ColumnChunk)`, `ReadOffsetIndex(Stream, ColumnChunk)`, `ReadBloomFilter(Stream, ColumnChunk)`.
- **`ParquetReadOptions` & `ParquetPredicate`**:
  - `Columns`: optional top-level column projection list.
  - `Predicate`: composable AST via `ParquetPredicate.Eq`, `Neq`, `Gt`, `Gte`, `Lt`, `Lte`, `Between`, `In`, `And`, `Or` with typed literals `ParquetValue.FromInt32`, `FromInt64`, `FromFloat`, `FromDouble`, `FromBoolean`, `FromString`, `FromBytes`.
  - `UsePageIndex` (default `true`) and `UseBloomFilters` (default `true`) prune row groups and individual pages before decoding.
- **`ParquetBloomFilter` & Low-Level Encodings**:
  - `ParquetBloomFilter`: 256-bit Split Block Bloom Filter (`OptimalNumBytes`, `InsertInt32`, `MightContainInt32`, `FromBitset`, and AVX2 `Avx.TestC` / ARM64 NEON `AdvSimd` probes).
  - `DeltaBinaryPackedCodec`, `DeltaByteArrayCodec`, `ByteStreamSplitCodec` in `Glacier.Formats.Parquet.Encodings`.

---

## 2. Arrow Memory Model, Compact IPC & Standard Apache Arrow IPC (`Glacier.Formats.Arrow`)

### Data Structures
- **`ArrowTypeId` / `ArrowType`**:
  - Primitive types: `Null`, `Boolean`, `Int8`, `UInt8`, `Int16`, `UInt16`, `Int32`, `UInt32`, `Int64`, `UInt64`, `Float16`, `Float`, `Double`, `Utf8`, `Binary`, `LargeUtf8`, `LargeBinary`, `FixedSizeBinary`, `Date32`, `Date64`, `Timestamp`, `Duration`, `Decimal128`, `Time64`.
  - Nested types: `Struct`, `List`, `Map` (with factory helpers `ArrowField.Struct`, `ArrowField.List`, `ArrowField.Map`, `ArrowField.FixedSizeBinary`, `ArrowField.Decimal`).
- **`ArrowColumn` & `ArrowRecordBatch`**:
  - Accessors: `GetInt32`, `GetInt64`, `GetFloat`, `GetDouble`, `GetBoolean`, `GetString`, `GetBytes`, `GetFixedBytes`, `GetListRange`, `IsNull`, plus `Children` for nested `Struct`/`List`/`Map` trees and zero-copy `Slice(offset, length)`.

### Compact Columnar IPC (`ArrowStreamWriter` / `ArrowStreamReader`)
- `ArrowStreamWriter(Stream, bool leaveOpen = false)` emits zero-allocation Compact IPC v1 frames (`GARR`).
- `ArrowStreamWriter(Stream, ArrowIpcOptions?, bool leaveOpen = false)` writes Compact IPC v2 when `Compression` is `ArrowIpcCompressionCodec.Lz4Frame` or `Zstd` (with configurable `MinSpaceSavings` and `ZstdCompressionLevel`).
- `ArrowStreamReader` auto-detects v1 and v2 streams transparently.

### Standard Apache Arrow FlatBuffers IPC (`ApacheArrowIpcWriter` / `ApacheArrowIpcReader`)
- **`ApacheArrowIpcWriter`**:
  - `WriteStream(Stream, ArrowSchema, IReadOnlyList<ArrowRecordBatch>, ArrowIpcOptions? = null)`
  - `WriteFile(string | Stream, ArrowSchema, IReadOnlyList<ArrowRecordBatch>, ArrowIpcOptions? = null)`
  - `WriteFileToBytes(ArrowSchema, IReadOnlyList<ArrowRecordBatch>, ArrowIpcOptions? = null)`
  - Emits standard Apache Arrow FlatBuffers `Schema`, `RecordBatch`, optional `LZ4_FRAME`/`ZSTD` `BodyCompression`, and `ARROW1` random-access file footers.
- **`ApacheArrowIpcReader`**:
  - `ReadFile(string)`, `ReadBytes(ReadOnlyMemory<byte>)`, `Read(Stream)` — automatically detects streaming IPC vs `ARROW1` random-access files, handles `DictionaryBatch`, buffer decompression, and nested schemas with zero reflection.

---

## 3. FastLanes SIMD & Bit-Unpacking (`Glacier.Formats.Encoding`)

- **`FastLanesBitUnpacker`**:
  - `Unpack16(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)`: AVX2 / scalar bit-unpacking of 16 32-bit lanes across `1..32` bits (`Unpack16_Vector256` accelerated).
  - `Unpack8Lanes64(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth)`: AVX2 / scalar bit-unpacking of 8 64-bit lanes across `1..64` bits (`Unpack8_64_Vector256` accelerated).
- **`VectorizedBitUnpacker`**:
  - Parquet RLE/Bit-Packed helper supporting `Avx512F`, `Avx2`, ARM64 NEON (`AdvSimd`), and scalar paths across 32-bit and 64-bit (`Unpack64`, `UnpackGeneric64`) values.

---

## 4. Checksums & Bloom Hashing (`Glacier.Formats.Hashing`)

- **`Crc32c`**: `Compute(ReadOnlySpan<byte>)` and `Update(uint, ReadOnlySpan<byte>)` using hardware `CRC32` intrinsics on x86/ARM64.
- **`XxHash64`**: `Compute(ReadOnlySpan<byte>, ulong seed = 0)`, `ComputeInt32`, `ComputeInt64`, `ComputeFloat`, and `ComputeDouble` implementing canonical XXH64 for Parquet Split Block Bloom Filters.
