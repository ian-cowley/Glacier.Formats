# Glacier.Formats Architecture

`Glacier.Formats` provides zero-dependency binary codecs structured around contiguous spans, pooled scratch buffers, and hardware intrinsics.

---

## Codec Architecture Overview

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028',
  'fontFamily': 'Inter, Segoe UI, sans-serif'
}}}%%
flowchart LR
    Batch["ArrowRecordBatch (Column Buffers)"] --> IPC["ArrowStreamWriter / Reader (Compact IPC v1)"]
    Batch --> PQW["ParquetWriter -> SnappyCodec + RLE + ThriftCompactWriter"]
    PQR["ParquetReader -> ThriftCompactReader + VectorizedBitUnpacker"] --> Batch
    Packed["Packed Bitstream"] --> FL["FastLanesBitUnpacker (AVX-512 / AVX2 / Scalar)"]
    Bytes["Byte Span"] --> CRC["Crc32c (SSE4.2 / ARM64 / Lookup)"]
```

---

## Subsystems

### 1. Glacier Compact Columnar IPC v1

Every framed message on the wire consists of:

1. **8-byte prefix:** `4`-byte little-endian `ContinuationMarker` + `4`-byte `metaLen` (validated against `ArrowIpcParser.MaxMetadataLength`).
2. **16-byte message header:** `1`-byte `ArrowMessageType` (`Schema` or `RecordBatch`) + `3`-byte reserved + `8`-byte `BodyLength` + `4`-byte `PayloadLength`.
3. **Aligned payload:** Schema field descriptors or `8`-byte batch header + `36`-byte fixed `ArrowColumnDescriptor` entries per column, followed by raw padded `NullBitmap`, `OffsetsBuffer`, and `DataBuffer` slices.

Hot-path serialization rents metadata buffers only above `1024` bytes (`stackalloc` below `1 KB`), avoiding GC allocations during `WriteRecordBatch`.

### 2. Parquet v1 Engine

- **Thrift Compact Protocol (`ThriftCompactWriter` / `ThriftCompactReader`):** Reads and writes Parquet `FileMetaData`, row groups, column chunks, and page headers directly over spans without code-generated Thrift runtime dependencies.
- **Nullability & Compression:** `FieldRepetitionType.Optional` columns encode/decode RLE definition levels via `ParquetRleCodec`. Data pages support `CompressionCodec.Uncompressed` and `CompressionCodec.Snappy` (`SnappyCodec`).

### 3. FastLanes SIMD & Hardware CRC-32C

- `FastLanesBitUnpacker` selects `Vector512` (AVX-512F), `Vector256` (AVX2 for `bitWidth <= 16`), direct `MemoryMarshal.Cast` (`bitWidth == 32`), or bit-remainder scalar decoding at JIT/AOT compile time.
- `Crc32c` processes `8` bytes per iteration on `Sse42.X64`, `4` bytes per iteration on 32-bit SSE4.2 or ARM64 `Crc32`, and finishes tail bytes through the precomputed Castagnoli lookup table.
