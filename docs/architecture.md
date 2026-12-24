# Architecture Overview (`v2.1.0`)

`Glacier.Formats` is a pure-managed, Native AOT-compatible (`IsAotCompatible=true`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, `<EnableAotAnalyzer>true</EnableAotAnalyzer>`, zero `System.Reflection`) .NET 10 library organized around three zero-copy columnar subsystems and hardware-accelerated primitives.

## System Topology

```mermaid
flowchart TB
    subgraph PublicAPIs["Public Columnar APIs"]
        PR["ParquetReader / ParquetWriter\n(V1 + V2, Nested Dremel, Pruning)"]
        CS["ArrowStreamReader / ArrowStreamWriter\n(Compact IPC v1 + v2 LZ4/Zstd)"]
        AA["ApacheArrowIpcReader / ApacheArrowIpcWriter\n(FlatBuffers Stream + ARROW1 File)"]
        FL["FastLanesBitUnpacker / VectorizedBitUnpacker\n(AVX2 + AVX512F + AdvSimd, 1..64-bit)"]
        HS["Crc32c & XxHash64\n(Hardware CRC32 + Bloom Hash)"]
    end

    subgraph CoreEngine["Internal Codecs & Metadata"]
        TC["ThriftCompactReader / Writer\n& ParquetThriftCodec"]
        Enc["ParquetDictionaryCodec / DeltaBinaryPackedCodec\nDeltaByteArrayCodec / ByteStreamSplitCodec"]
        Idx["ColumnIndex / OffsetIndex / ParquetBloomFilter\n& ParquetPredicate"]
        Cmp["ParquetCompression\n(Uncompressed, Snappy, Gzip, Brotli, Lz4, Lz4Raw, Zstd)"]
        FB["ArrowFlatBuffers\n(Zero-Reflection FlatBuffers Wire Codec)"]
    end

    PR --> TC
    PR --> Enc
    PR --> Idx
    PR --> Cmp
    PR --> FL
    Idx --> HS
    CS --> Cmp
    AA --> FB
    AA --> Cmp
    Enc --> FL
```

## Subsystems

### 1. Apache Parquet v1 & v2 Subsystem (`Glacier.Formats.Parquet`)
- **Zero-Reflection Thrift Compact Protocol:** `ThriftCompactReader` and `ThriftCompactWriter` serialize and deserialize `FileMetaData`, `RowGroup`, `ColumnChunk`, `PageHeader`, `DataPageHeaderV2`, `ParquetStatistics`, `ParquetLogicalType`, `ColumnIndex`, `OffsetIndex`, and `BloomFilterHeader` directly into `IBufferWriter<byte>` / `ReadOnlySpan<byte>` without runtime reflection.
- **Encodings & Pages:** Supports both `DataPageV1` (`PageType.DataPage`) and `DataPageV2` (`PageType.DataPageV2` with uncompressed definition/repetition levels and selective value compression). Implements `PLAIN`, `RLE_DICTIONARY` / `PLAIN_DICTIONARY`, `DELTA_BINARY_PACKED`, `DELTA_LENGTH_BYTE_ARRAY`, `DELTA_BYTE_ARRAY`, `BYTE_STREAM_SPLIT`, and `RLE` booleans.
- **Compression:** Supports `Uncompressed`, `Snappy` (pure C# `SnappyCodec`), `Gzip`, `Brotli`, `Lz4` (Hadoop framed + raw fallback), `Lz4Raw` (`K4os.Compression.LZ4`), and `Zstd` (`ZstdSharp.Port`).
- **Nested Dremel & Pruning:** `ParquetSchemaTree` and `DremelCodec` map nested `Struct`, `List`, and `Map` Arrow fields to Parquet repetition/definition levels. `ParquetReadOptions` enables column projection, row-group statistics pruning, `ColumnIndex` / `OffsetIndex` page skipping, and 256-bit Split Block `ParquetBloomFilter` equality pruning via `ParquetPredicate`.

### 2. Arrow Memory Model, Compact IPC & Standard Apache Arrow IPC (`Glacier.Formats.Arrow`)
- **Zero-Copy RecordBatches:** `ArrowRecordBatch` and `ArrowColumn` hold Arrow validity bitmaps, offset buffers (including `List`, `Map`, `Utf8`, `Binary`, `LargeUtf8`, `LargeBinary`), child columns (`Struct`/`List`/`Map`), and data buffers over `ReadOnlyMemory<byte>`.
- **Compact Columnar IPC (v1 & v2):** `ArrowStreamWriter` and `ArrowStreamReader` stream schemas and batches with `0x52524147` (`GARR`) framing. v2 adds optional per-buffer `LZ4_FRAME` and `ZSTD` compression (`ArrowIpcOptions`) while keeping v1 uncompressed streaming 100% compatible.
- **Standard Apache Arrow IPC:** `ApacheArrowIpcWriter`, `ApacheArrowIpcReader`, and `ArrowFlatBuffers` implement standard Apache Arrow FlatBuffers IPC streams and `ARROW1` random-access files with `BodyCompression` (`LZ4_FRAME`, `ZSTD`), `DictionaryBatch` support, and nested types—with zero reflection or schema-codegen dependency.

### 3. SIMD Bit-Unpacking & Checksums (`Glacier.Formats.Encoding`, `Glacier.Formats.Hashing`)
- **FastLanes & Parquet RLE/BP:** `FastLanesBitUnpacker` provides `Unpack16` / `Unpack16_Vector256` (1–32 bits) and `Unpack8Lanes64` / `Unpack8_64_Vector256` (1–64 bits) using AVX2 shuffle/shift kernels, while `VectorizedBitUnpacker` and `ByteStreamSplitCodec` add `Avx512F` and ARM64 NEON (`AdvSimd`) paths across 32-bit and 64-bit (`Unpack64`, `UnpackGeneric64`) values.
- **Hashing & Bloom Probes:** `Crc32c` uses x86 SSE4.2 `Crc32` / ARM `Crc32` intrinsics with a Sarwate lookup fallback; `XxHash64` implements canonical XXH64 (`Parquet` Bloom Filter spec) paired with `Avx.TestC` and ARM64 NEON `AdvSimd` 256-bit block probes in `ParquetBloomFilter`.
