# Glacier.Formats v2.0.0 Upgrade Plan

## 1. Executive Summary

`Glacier.Formats` (`v1.0.1`) serves as the Tier 0 serialization layer across the Glacier ecosystem (`Glacier.Polaris`, `Glacier.Storage`, `Glacier.Sql`, `Glacier.Data`). While `v1.0.1` delivers fast zero-dependency Parquet v1 (`PLAIN` + `Uncompressed`/`Snappy`), Compact Columnar IPC v1, AVX-512/AVX2 `FastLanesBitUnpacker`, and hardware `Crc32c`, it leaves critical Parquet v1/v2, Arrow IPC, compression, and metadata pruning gaps:

1. **Parquet encoding gap:** `ParquetReader` currently throws `NotSupportedException` on any encoding other than `ParquetEncoding.Plain` (`RLE_DICTIONARY`, `PLAIN_DICTIONARY`, `DELTA_BINARY_PACKED`, `DELTA_LENGTH_BYTE_ARRAY`, `DELTA_BYTE_ARRAY`, `BYTE_STREAM_SPLIT`), and `ParquetWriter` only writes `DataPage` v1 with `PLAIN`.
2. **Parquet page & compression gap:** `DataPageHeaderV2` (`PageType.DataPageV2`) is unimplemented, and `ParquetReader`/`ParquetWriter` reject `Zstd`, `Gzip`, `Brotli`, and `Lz4Raw` (`CompressionCodec` `2`, `4`, `5`, `6`, `7`).
3. **Nested schema & logical type gap:** `ParquetReader` flattens `SchemaElement[1..N]` linearly (`MaxRepLevel = 0`, `MaxDefLevel <= 1`) with no `LogicalType` union decoding and no `Struct`/`List`/`Map` Dremel shredding or materialization.
4. **Metadata pruning & Bloom filter gap:** `ColumnMetaData` ignores `Statistics`, `ColumnIndex`, `OffsetIndex`, and `BloomFilter` (`Split Block Bloom Filter` with `xxHash64`), forcing full column scans even when predicates or projections could skip row groups and pages.
5. **Arrow IPC compression & standard wire interop gap:** Compact Columnar IPC v1 has no buffer compression (`LZ4_FRAME` / `ZSTD`), and there is no standard Apache Arrow FlatBuffers IPC (`ARROW1` file/stream) reader/writer for cross-language interop.
6. **SIMD unpacking gaps:** `FastLanesBitUnpacker.Unpack16_Vector256` falls back to scalar for `bitWidth > 16`, `Unpack8Lanes64` has no AVX2 path, and `VectorizedBitUnpacker` lacks AVX-512F and SIMD prefix-sum/byte-stream-split kernels.

`Glacier.Formats v2.0.0` closes all six gaps while preserving **100% source and binary backward compatibility** with `v1.0.1` public APIs, maintaining full Native AOT compatibility (`IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`, zero `System.Reflection` in `src/`), and keeping hot paths allocation-free via `ArrayPool<T>`, `stackalloc`, and `Vector512`/`Vector256` intrinsics.

---

## 2. Current-State Audit (`v1.0.1`)

### 2.1 Repository Layout & Tooling
- **Solution & Project:** `Glacier.Formats.slnx`, `src/Glacier.Formats/Glacier.Formats.csproj` (`v1.0.1`, `net10.0`, `IsAotCompatible=true`, `TreatWarningsAsErrors=true`, `TieredPGO=true`, `InternalsVisibleTo` for `Glacier.Formats.Tests` and `Glacier.Storage`). Note: `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>` and `<EnableAotAnalyzer>true</EnableAotAnalyzer>` are not yet enabled in `Glacier.Formats.csproj`.
- **Tests:** `tests/Glacier.Formats.Tests/Glacier.Formats.Tests.csproj` (xUnit `2.9.3`, `127` passing tests across 10 test files).
- **Benchmarks:** No dedicated `benchmarks/` project currently exists in `Glacier.Formats/` (`docs/benchmarks.md` documents standalone measurements).
- **Package Management & CI:** `Directory.Packages.props` defers to root `PolarsPlus/Directory.Packages.props` when present (`_RootPackagesPropsLoaded`). `.github/workflows/publish-nuget.yml` restores, builds, tests, packs `src/Glacier.Formats/Glacier.Formats.csproj`, and publishes via OIDC to NuGet.org and GitHub Packages.

### 2.2 Source Audit (`src/Glacier.Formats/`)
| File | Current Scope | Key Limitations / Gaps Identified |
| :--- | :--- | :--- |
| `Parquet/ParquetReader.cs` (`L15-501`) | Reads `PAR1` header/footer, `FileMetaData` via `ThriftSpanReader`, multi-row-group merge | Line `193-196` throws `NotSupportedException` for any encoding != `ParquetEncoding.Plain`; rejects `DataPageV2` (`L187-190`) and `DictionaryPage`; rejects codecs != `Uncompressed`/`Snappy` (`L242-245`); assumes flat 1-level schema (`L102-109`); ignores `Statistics`, `ColumnIndex`, `OffsetIndex`, `BloomFilter`. |
| `Parquet/ParquetWriter.cs` (`L14-603`) | Writes `PAR1`, `DataPage` v1 `PLAIN` + RLE def levels (`max_def=1`), zero-copy uncompressed fixed path | Rejects codecs != `Uncompressed`/`Snappy` (`L80-83`); no dictionary, delta, or `BYTE_STREAM_SPLIT` encodings; no `DataPageV2`; no statistics, page indexes, Bloom filters, or nested schemas. |
| `Parquet/ParquetMetadata.cs` (`L7-199`) | Core Thrift model POCOs (`SchemaElement`, `ColumnMetaData`, `RowGroup`, `FileMetaData`, `PageHeader`, `DataPageHeader`, `DictionaryPageHeader`) | Missing `CompressionCodec.Lz4Raw`, `ParquetEncoding.ByteStreamSplit`, `DataPageHeaderV2`, `Statistics`, `ColumnIndex`, `OffsetIndex`, `PageLocation`, `LogicalType`, `BloomFilterHeader`, `KeyValue`, `SortingColumn`, `PageEncodingStats`, `TypeLength`, `Scale`, `Precision`, `FieldId`. |
| `Parquet/ParquetThriftCodec.cs` (`L10-803`) & `ThriftCompactProtocol.cs` (`L13-1065`) | Pure C# stream/buffer/span Thrift Compact Protocol codec | Skips unknown fields (`Statistics`, `DataPageHeaderV2`, `LogicalType`, `ColumnIndex`, `OffsetIndex`, `BloomFilterHeader`). `ThriftSpanReader` lacks `ReadDouble()`/`ReadBinary()`/`ReadBool()` helpers needed for `Statistics` & `ColumnIndex`. |
| `Parquet/ParquetRleCodec.cs` (`L9-302`) | Hybrid RLE/bit-packed encoder & decoder (`0..32` bits) | Complete for `0..32` bits; `Decode` delegates bit-packed runs to `VectorizedBitUnpacker.Unpack`. |
| `Parquet/SnappyCodec.cs` (`L15-486`) | Pure C# unsafe Snappy block codec | Fast and dependency-free (`19.5 GB/s` compress, `11.5 GB/s` decompress on repeating payload). |
| `Parquet/VectorizedBitUnpacker.cs` (`L16-368`) | `Vector256` (AVX2) 1/2/4/8/16-bit + `FastLanesBitUnpacker` dispatch + scalar fallback | Missing AVX-512F acceleration for 1/2/4/8/16-bit and missing SIMD delta/prefix-sum kernels. |
| `Encoding/FastLanesBitUnpacker.cs` (`L13-463`) & `.Tables.cs` | 16-lane 32-bit (`Avx512F` 1..32b, `Avx2` 1..16b) & 8-lane 64-bit (`Avx512F` 1..64b) | `Avx2` 32-bit falls back to scalar for `17..31`-bit (`L91`); `Unpack8Lanes64` has no AVX2 path (`L317-324`). |
| `Arrow/ArrowTypes.cs`, `ArrowRecordBatch.cs`, `ArrowColumnDescriptor.cs`, `ArrowIpcFramer.cs`, `ArrowStreamReader.cs`, `ArrowStreamWriter.cs` | Glacier Compact Columnar IPC v1 (`8B` prefix + `16B` header + `36B` descriptors), 20 primitive/varlen `ArrowTypeId` values, zero-copy `Slice` | No nested `Struct`/`List`/`Map` types or child `ArrowColumn` buffers; no buffer compression (`LZ4_FRAME`/`ZSTD`); no standard Apache Arrow FlatBuffers IPC (`ARROW1`) interoperability. |
| `Hashing/Crc32c.cs` (`L13-118`) | SSE4.2 / ARM64 / table Castagnoli CRC-32C | Complete and zero-alloc; missing `XxHash64` (needed for Parquet Split Block Bloom Filters). |

### 2.3 Downstream Ecosystem Compatibility Surface
`Glacier.Polaris`, `Glacier.Storage`, `Glacier.Sql`, and `Glacier.Data` depend directly on:
- `ArrowTypeId` (`0..19`), `ArrowType`, `ArrowField`, `ArrowSchema`, `ArrowColumn`, `ArrowRecordBatch`, `ArrowColumnDescriptor`, `ArrowIpcParser`, `ArrowStreamWriter`, `ArrowStreamReader`.
- `ParquetReader`, `ParquetWriter`, `CompressionCodec`, `ParquetEncoding`, `ParquetType`, `FieldRepetitionType`, `ParquetRleCodec`, `SnappyCodec`, `VectorizedBitUnpacker`, `ThriftCompactWriter`/`Reader`, `ParquetThriftCodec`.
- `FastLanesBitUnpacker`, `IFastLanesBitUnpacker`, `Crc32c`.

All existing public signatures, enum numeric values, and Compact IPC v1 wire behavior will remain **100% preserved**.

---

## 3. 2025-2026 Apache Parquet & Arrow IPC Specification Alignment

1. **Parquet DataPageV2 (`DataPageHeaderV2`, Thrift field 8 in `PageHeader`):**
   - Stores `num_values`, `num_nulls`, `num_rows`, `encoding`, `definition_levels_byte_length`, `repetition_levels_byte_length`, `is_compressed` (default `true`), and optional `statistics`.
   - Repetition levels and definition levels are stored **uncompressed** at the start of the page payload **without** the 4-byte RLE length prefix used in `DataPage` v1 (their exact byte lengths are given in `DataPageHeaderV2`). Only the encoded values slice is compressed when `is_compressed == true`.
2. **Parquet Encodings (`Encodings.md`):**
   - `RLE_DICTIONARY` (`8`) & `PLAIN_DICTIONARY` (`2`): `DictionaryPage` (first page in chunk, `DictionaryPageOffset`) stores `PLAIN`-encoded unique values; data pages contain a 1-byte bit-width prefix (`0..32`) followed by `ParquetRleCodec`-encoded dictionary indices (only for non-null values where `defLevel == maxDefLevel`).
   - `DELTA_BINARY_PACKED` (`5`, `INT32`/`INT64`): 4-ULEB128 header (`blockSize` multiple of 128, `miniblocksPerBlock` divisor yielding multiples of 32, `totalValueCount`, ZigZag `firstValue`), followed by blocks of (`ZigZag minDelta`, `miniblocksPerBlock` 1-byte bitwidths, bit-packed relative deltas in LSB-first Parquet order).
   - `DELTA_LENGTH_BYTE_ARRAY` (`6`, `BYTE_ARRAY`): `DELTA_BINARY_PACKED` lengths array followed by concatenated raw byte payloads.
   - `DELTA_BYTE_ARRAY` (`7`, `BYTE_ARRAY`/`FIXED_LEN_BYTE_ARRAY`): `DELTA_BINARY_PACKED` prefix lengths + `DELTA_LENGTH_BYTE_ARRAY` suffixes (incremental front-coding).
   - `BYTE_STREAM_SPLIT` (`9`, `FLOAT`, `DOUBLE`, `INT32`, `INT64`, `FIXED_LEN_BYTE_ARRAY`): `K` parallel byte streams of length `N` (all byte-0 values, then byte-1 values, ..., byte-`(K-1)` values) with no internal header or padding.
3. **Parquet Compression Codecs:**
   - `UNCOMPRESSED` (`0`), `SNAPPY` (`1`), `GZIP` (`2`), `BROTLI` (`4`), `LZ4` (`5`, legacy Hadoop 8-byte block framing / raw fallback), `ZSTD` (`6`), `LZ4_RAW` (`7`, standard raw LZ4 block format per `parquet-format` 2.9+).
4. **Parquet Nested Schemas (`Struct`, `List`, `Map`) & `LogicalType`:**
   - Dremel tree shredding/reconstruction over `SchemaElement` depth-first traversal (`num_children`), computing `max_rep_level` (count of `REPEATED` ancestors) and `max_def_level` (sum of `OPTIONAL` + `REPEATED` ancestors).
   - Standard 3-level `LIST` (`optional/required group (LIST)` -> `repeated group list` -> `element`) and `MAP` (`optional/required group (MAP)` -> `repeated group key_value` -> `key`, `value`) as well as 2-level legacy `LIST` compatibility on read.
   - `LogicalType` Thrift union (field 10 on `SchemaElement`: `STRING`, `MAP`, `LIST`, `ENUM`, `DECIMAL`, `DATE`, `TIME`, `TIMESTAMP`, `INTEGER`, `JSON`, `BSON`, `UUID`, `FLOAT16`) alongside `ConvertedType` compatibility.
5. **Parquet Statistics, Page Index, and Split Block Bloom Filters:**
   - `Statistics` (min/max values in canonical `PLAIN` order, `null_count`, `distinct_count`, `is_min_value_exact`, `is_max_value_exact`) at RowGroup (`ColumnMetaData` field 12) and Page levels.
   - `ColumnIndex` (`null_pages`, `min_values`, `max_values`, `boundary_order`, `null_counts`) & `OffsetIndex` (`PageLocation`: `offset`, `compressed_page_size`, `first_row_index`) written immediately before the footer and referenced from `ColumnChunk` fields `4..7`.
   - `Split Block Bloom Filter` (`parquet-format` 2.10+): `XXHASH` (`xxHash64` seed `0` over `PLAIN`-encoded bytes), upper 32 bits select one 256-bit block (`(uint)(((ulong)upper32 * (ulong)numBlocks) >> 32)`), lower 32 bits multiplied by the 8 canonical `SALT` constants (`0x47b6137b`, `0x44974d91`, `0x8824ad5b`, `0xa2b7289d`, `0x705495c7`, `0x2df1424b`, `0x9efc4947`, `0x5c6bfb31`) shifted right by 27 to set/probe 1 bit in each of the 8 `uint32` words.
6. **Arrow IPC Buffer Compression & Wire Interop:**
   - Compact Columnar IPC v2 extends `ArrowStreamWriter`/`ArrowStreamReader` with `ArrowIpcOptions` (`ArrowIpcCompression.None | Lz4Frame | Zstd`), encoding compression metadata in the previously reserved header bytes `[1..3]` while remaining 100% readable for v1 uncompressed streams.
   - Per-buffer compression follows the Arrow IPC 8-byte uncompressed-length prefix convention (`-1L` signals uncompressed bypass when compressed bytes do not achieve net savings).
   - Dedicated `ApacheArrowIpcReader` / `ApacheArrowIpcWriter` implements standard Apache Arrow IPC Stream and `ARROW1` File formats via pure C# zero-reflection FlatBuffers framing (`Schema`, `RecordBatch`, `DictionaryBatch`, `BodyCompression` with `LZ4_FRAME = 0` and `ZSTD = 1`).

---

## 4. Target Architecture

```mermaid
flowchart TB
    subgraph PublicAPIs["Public APIs (100% v1.0.1 Compatible + v2.0.0 Extensions)"]
        PQ["ParquetReader / ParquetWriter / ParquetReadOptions / ParquetWriteOptions"]
        IPC1["ArrowStreamReader / ArrowStreamWriter (Compact IPC v1 & v2)"]
        IPC2["ApacheArrowIpcReader / ApacheArrowIpcWriter (ARROW1 FlatBuffers)"]
        SIMD["FastLanesBitUnpacker / VectorizedBitUnpacker / ByteStreamSplitCodec"]
        HASH["Crc32c / XxHash64 / ParquetBloomFilter"]
    end

    subgraph EncodingsAndCodecs["Encodings & Compression"]
        ENC["PLAIN | RLE_DICTIONARY | DELTA_BINARY_PACKED | DELTA_LENGTH_BYTE_ARRAY | DELTA_BYTE_ARRAY | BYTE_STREAM_SPLIT"]
        COMP["Uncompressed | Snappy (Pure C#) | Zstd (ZstdSharp.Port) | LZ4_RAW & LZ4_FRAME (K4os.Compression.LZ4) | Gzip & Brotli (BCL)"]
        DREMEL["ParquetSchemaTree + Dremel Shredder / Materializer (Struct, List, Map)"]
    end

    subgraph PruningAndIndexes["Metadata & Pruning"]
        STATS["RowGroup Statistics & ParquetPredicate Pushdown"]
        IDX["ColumnIndex & OffsetIndex (Page Skipping)"]
        BF["Split Block Bloom Filter (AVX2 + Scalar)"]
    end

    PQ --> ENC
    PQ --> COMP
    PQ --> DREMEL
    PQ --> STATS
    PQ --> IDX
    PQ --> BF
    ENC --> SIMD
    BF --> HASH
    IPC1 --> COMP
    IPC2 --> COMP
```

### Dependencies & Native AOT Strategy
- **Pure managed, zero-reflection dependencies:**
  - `K4os.Compression.LZ4` (`1.3.8`, pure managed C#, zero transitive dependencies on `net6.0+`, MIT) for `LZ4_RAW` / `LZ4` block compression and `LZ4_FRAME` framing.
  - `ZstdSharp.Port` (`0.8.7`, pure managed C#, zero transitive dependencies on `net5.0+`, MIT) for `ZSTD` compression.
  - .NET 10 BCL `System.IO.Compression.GZipStream` and `BrotliEncoder`/`BrotliDecoder` for `GZIP` and `BROTLI`.
  - Pure C# `SnappyCodec` (zero external dependencies) for `SNAPPY`.
- **Test-only interop packages (`Glacier.Formats.Tests`):** `Parquet.Net` (`5.6.1`) and `Apache.Arrow` (`22.1.0`) for independent wire-level cross-validation.
- **MSBuild / AOT properties:** Enable `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, `<EnableAotAnalyzer>true</EnableAotAnalyzer>`, `<IsAotCompatible>true</IsAotCompatible>`, `<Version>2.0.0</Version>`. Zero `System.Reflection`, zero `Type.GetType`, zero dynamic codegen in `src/Glacier.Formats`.

---

## 5. Prioritized Workstreams (P0 / P1 / P2)

### P0 — Core Parquet v1/v2 Encodings, Codecs, Pages & Nested Types
1. **Project & Package Wiring (`Glacier.Formats.csproj`, `Directory.Packages.props`):**
   - Bump `Glacier.Formats.csproj` to `2.0.0`, add `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>` and `<EnableAotAnalyzer>true</EnableAotAnalyzer>`, add `K4os.Compression.LZ4` and `ZstdSharp.Port` cleanly for both standalone and monorepo CPM builds.
2. **Parquet Compression Subsystem (`src/Glacier.Formats/Parquet/ParquetCompression.cs`):**
   - Add `Lz4Raw = 7` to `CompressionCodec`; support `Uncompressed`, `Snappy`, `Gzip`, `Brotli`, `Lz4` (read Hadoop framed + raw fallback; write standard), `Zstd`, and `Lz4Raw` across `ParquetReader` and `ParquetWriter` using pooled scratch buffers.
3. **Thrift Metadata Expansion (`ParquetMetadata.cs`, `ParquetThriftCodec.cs`, `ThriftCompactProtocol.cs`):**
   - Add `ByteStreamSplit = 9` to `ParquetEncoding`.
   - Add `DataPageHeaderV2`, `Statistics`, `ColumnIndex`, `OffsetIndex`, `PageLocation`, `BoundaryOrder`, `LogicalType` (union), `SortingColumn`, `PageEncodingStats`, `BloomFilterHeader`, and `KeyValue` to `ParquetMetadata.cs` and `ParquetThriftCodec.cs` (both stream and `ThriftSpanReader` / `ThriftBufferWriter` paths).
4. **Parquet Encodings (`src/Glacier.Formats/Parquet/Encodings/`):**
   - `DictionaryCodec`: `DictionaryPage` decoding (`PLAIN` for fixed/varlen types) + `RLE_DICTIONARY` (`8`) and `PLAIN_DICTIONARY` (`2`) RLE index decoding; automatic dictionary encoding in `ParquetWriter` (enabled via `ParquetWriteOptions`, falling back to `PLAIN` when cardinality exceeds threshold).
   - `DeltaBinaryPackedCodec`: `DELTA_BINARY_PACKED` (`5`) encoder & decoder for `Int32` & `Int64`, with SIMD `Vector256`/`Vector512` prefix-sum reconstruction and `VectorizedBitUnpacker` miniblock decoding.
   - `DeltaByteArrayCodec`: `DELTA_LENGTH_BYTE_ARRAY` (`6`) and `DELTA_BYTE_ARRAY` (`7`) encoders & decoders for `ByteArray` and `FixedLenByteArray`.
   - `ByteStreamSplitCodec`: `BYTE_STREAM_SPLIT` (`9`) encoder & decoder for `Float`, `Double`, `Int32`, `Int64`, and `FixedLenByteArray` with AVX2/SSSE3 SIMD scatter/gather transposition.
5. **DataPageV2 Support (`ParquetReader.cs`, `ParquetWriter.cs`):**
   - Decode `PageType.DataPageV2` (uncompressed rep/def levels without 4B prefix + optionally compressed values slice) and write `DataPageV2` when configured via `ParquetWriteOptions.PageVersion = ParquetPageVersion.V2`.
6. **Nested `Struct` / `List` / `Map` & Extended Arrow Types (`ArrowTypes.cs`, `ArrowRecordBatch.cs`, `ParquetSchemaTree.cs`, `DremelCodec.cs`):**
   - Add `ArrowTypeId` members (`Struct = 20`, `List = 21`, `Map = 22`, `FixedSizeBinary = 23`, `Float16 = 24`, `LargeUtf8 = 25`, `LargeBinary = 26`), factory helpers on `ArrowType` & `ArrowField`, and `Children` support on `ArrowField` & `ArrowColumn` (including `Slice` propagation) with 100% `v1.0.1` constructor compatibility.
   - Implement `ParquetSchemaTree` (full `LogicalType` + `ConvertedType` + rep/def max level resolution) and `DremelCodec` (shredding `ArrowColumn` trees into leaf rep/def streams on write and reconstructing `Struct`/`List`/`Map` columns on read).

### P1 — Pruning, Page Indexes, Bloom Filters, Arrow IPC Compression & SIMD FastLanes
7. **Hashing & Split Block Bloom Filters (`XxHash64.cs`, `ParquetBloomFilter.cs`):**
   - Zero-alloc `XxHash64` (`Compute`, seed `0` default) and Parquet Split Block Bloom Filter (`Insert`, `MightContain`, `Serialize`/`Deserialize` with `BloomFilterHeader`, AVX2 8-lane probe/insert + scalar fallback).
8. **Statistics, Page Index & Predicate Pushdown (`ParquetReadOptions.cs`, `ParquetPredicate.cs`):**
   - Write & read `Statistics`, `ColumnIndex`, and `OffsetIndex`.
   - Add `ParquetReader.InspectMetadata(...)` and `ParquetReader.ReadStream(Stream, ParquetReadOptions)` supporting column projection (`Columns`), row-group/page min-max pruning (`ParquetPredicate`: `Eq`, `Neq`, `Gt`, `Gte`, `Lt`, `Lte`, `Between`, `In`, `And`, `Or`), and Bloom filter row-group pruning.
9. **Arrow IPC Compression & Standard Apache Arrow IPC (`ArrowIpcCompression.cs`, `ArrowStreamWriter.cs`, `ArrowStreamReader.cs`, `ApacheArrowIpc.cs`):**
   - Extend `ArrowStreamWriter`/`ArrowStreamReader` with `ArrowIpcOptions` supporting `None`, `Lz4Frame`, and `Zstd` per-buffer compression, nested `Children` serialization, and dictionary/extended types, while reading all v1 frames transparently.
   - Implement `ApacheArrowIpcWriter` and `ApacheArrowIpcReader` for standard Apache Arrow FlatBuffers Stream and `ARROW1` File formats (`BodyCompression` `LZ4_FRAME` and `ZSTD`, `DictionaryBatch`, `Struct`/`List`/`Map`), cross-tested against `Apache.Arrow` `22.1.0`.
10. **Zero-Alloc SIMD FastLanes & Bit-Unpacking Upgrades (`FastLanesBitUnpacker.cs`, `VectorizedBitUnpacker.cs`):**
    - Add AVX2 `Unpack16_Vector256` support for `bitWidth` `17..31`, AVX2 `Unpack8_64_Vector256`, AVX-512F paths in `VectorizedBitUnpacker`, and SIMD prefix-sum helpers for `DELTA_BINARY_PACKED`.

### P2 — Benchmarks, Docs, Interop & Verification
11. **Benchmarks Project (`benchmarks/Glacier.Formats.Benchmarks/`):**
    - Standalone `--standalone` Release benchmark runner + BenchmarkDotNet suites covering all v2 codecs (`Zstd`, `Lz4Raw`, `Gzip`, `Snappy`), encodings (`RLE_DICTIONARY`, `DELTA_BINARY_PACKED`, `DELTA_BYTE_ARRAY`, `BYTE_STREAM_SPLIT`), Bloom filter probe/insert, page pruning, Arrow IPC v2 LZ4/Zstd, Apache Arrow IPC, and FastLanes SIMD widths `1..32` & `1..64`.
12. **Tests (`tests/Glacier.Formats.Tests/V2UpgradeTests.cs`) & Docs:**
    - Comprehensive unit, round-trip, negative/corruption, `Parquet.Net` & `Apache.Arrow` interop, zero-allocation (`GC.GetAllocatedBytesForCurrentThread`), and Native AOT tests.
    - Update `README.md`, `CHANGELOG.md`, `docs/benchmarks.md`, `docs/architecture.md`, `docs/manual.md`, `docs/tutorials/01_getting_started.md`, and `.github/workflows/publish-nuget.yml`.

---

## 6. Verification & Acceptance Criteria

1. **Build & Test:** `dotnet build Glacier.Formats.slnx -c Release -p:NuGetAudit=false` (`0` warnings, `0` errors) and `dotnet test Glacier.Formats.slnx -c Release -p:NuGetAudit=false` (100% pass, including `Parquet.Net 5.6.1` & `Apache.Arrow 22.1.0` interop tests).
2. **Native AOT Smoke Check:** `dotnet publish samples/Glacier.Formats.Demo/Glacier.Formats.Demo.csproj -c Release -r win-x64 -p:PublishAot=true -p:NuGetAudit=false -p:TargetLatestRuntimePatch=false -p:RuntimeFrameworkVersion=10.0.15 -p:IlcFrameworkPackageVersion=10.0.15 --source "$env:USERPROFILE\.nuget\packages" -p:RestoreFallbackFolders=""` with `0` `IL2xxx`/`IL3xxx` warnings and clean execution of the native binary.
3. **Hygiene & Security:** Zero `System.Reflection` / `NotImplementedException` / prohibited wording in `src/`, and `python ..\scripts\security_check.py .` exits `0`.
4. **Benchmarks:** Real Release hardware numbers measured and recorded in `docs/benchmarks.md` and `README.md`.

---

## 7. Execution & Verification Summary (Completed)

- **Branch & Version:** `feat/v2-major-upgrade` (off `main`), `Glacier.Formats` `2.0.0`, `IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`.
- **Implemented Scope:** All P0, P1, and P2 deliverables completed (`RLE_DICTIONARY`/`PLAIN_DICTIONARY`, `DELTA_BINARY_PACKED`, `DELTA_LENGTH_BYTE_ARRAY`, `DELTA_BYTE_ARRAY`, `BYTE_STREAM_SPLIT`, `RLE` bools, `DATA_PAGE_V2`, `ZSTD`/`LZ4_RAW`/`LZ4`/`GZIP`/`BROTLI`, nested `Struct`/`List`/`Map`, `ColumnIndex`/`OffsetIndex`/row-group pruning, 256-bit Split Block `ParquetBloomFilter` + `XxHash64`, Compact IPC v2 `LZ4_FRAME`/`ZSTD`, standard Apache Arrow FlatBuffers IPC Stream & `ARROW1` File reader/writer, AVX2 1..32 & 1..64 `FastLanesBitUnpacker`, AVX-512F `VectorizedBitUnpacker`).
- **Build & Test:** Verified `dotnet build Glacier.Formats.slnx -c Release --no-incremental -p:NuGetAudit=false` (`0` warnings, `0` errors) and `dotnet test Glacier.Formats.slnx -c Release --no-build -p:NuGetAudit=false` (`153` passed, `0` failed, `0` skipped), including `Parquet.Net 5.6.1` and `Apache.Arrow 22.1.0` bidirectional interoperability tests.
- **Native AOT Smoke Check:** `dotnet publish samples/Glacier.Formats.Demo/Glacier.Formats.Demo.csproj -c Release -r win-x64 -p:PublishAot=true` succeeded with `0` IL/trim/AOT warnings, and `Glacier.Formats.Demo.exe` executed with exit code `0`.
- **Security & Hygiene:** `python ..\scripts\security_check.py .` passed with `0` findings; `0` `System.Reflection` or `NotImplementedException` usages in handwritten `src/`.
