# Glacier.Formats User Manual

This manual documents the four namespaces in `Glacier.Formats` as implemented in `src/Glacier.Formats`.

---

## 1. Parquet v1 Reader & Writer (`Glacier.Formats.Parquet`)

### Writing Parquet Files & Buffers

`ParquetWriter` serializes one or more `ArrowRecordBatch` instances (one row group per batch) using `CompressionCodec.Snappy` (default) or `CompressionCodec.Uncompressed`:

```csharp
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;

ParquetWriter.WriteFile("events.parquet", batch, CompressionCodec.Snappy);
ParquetWriter.WriteFile("multi_rg.parquet", batches, CompressionCodec.Uncompressed);
byte[] bytes = ParquetWriter.WriteToBytes(batch);
```

Supported encodings:

- `PLAIN` value encoding across required and optional (`FieldRepetitionType.Optional`) nullable columns.
- RLE/bit-packed definition levels (`ParquetRleCodec`).
- Thrift Compact Protocol (`ThriftCompactWriter` / `ParquetThriftCodec`) for `FileMetaData`, `SchemaElement`, `RowGroup`, and `PageHeader`.

### Reading Parquet Files & Buffers

```csharp
ArrowRecordBatch single = ParquetReader.ReadFile("events.parquet");
ArrowRecordBatch fromBytes = ParquetReader.ReadBytes(parquetBytes);
ArrowRecordBatch fromStream = ParquetReader.ReadStream(seekableStream);
```

Multi-row-group Parquet files automatically merge across row groups into unified column buffers.

### Pure C# Snappy (`SnappyCodec`)

```csharp
int maxLen = SnappyCodec.GetMaxCompressedLength(rawSpan.Length);
byte[] compressed = new byte[maxLen];
int written = SnappyCodec.Compress(rawSpan, compressed);
```

`SnappyCodec` uses dynamic power-of-2 hash tables (`stackalloc` up to `4 KB`, `ArrayPool<byte>.Shared` above) and 64-bit unaligned copies.

---

## 2. Glacier Compact Columnar IPC v1 (`Glacier.Formats.Arrow`)

`Glacier.Formats.Arrow` defines in-memory columnar structures and streaming binary framing. This protocol uses a compact fixed header/descriptor layout instead of FlatBuffers and is **not** wire-compatible with Apache Arrow FlatBuffers IPC.

### Building Schemas & Record Batches

Available `ArrowTypeId` types include `Null`, `Boolean`, `Int8`, `UInt8`, `Int16`, `UInt16`, `Int32`, `UInt32`, `Int64`, `UInt64`, `Float`, `Double`, `Utf8`, `Binary`, `Date32`, `Date64`, `Timestamp`, `Duration`, `Decimal128`, and `Time64`:

```csharp
var schema = new ArrowSchema([
    new ArrowField("id", ArrowType.Int32, isNullable: false),
    new ArrowField("score", ArrowType.Double, isNullable: true)
]);
```

Inspect values via `ArrowColumn`:

- `column.IsNull(index)` — Checks the LSB-first `NullBitmap` (`1` = valid, `0` = null).
- `column.AsSpan<T>()` — Reinterprets fixed-width `DataBuffer` bytes without copying.
- `column.GetInt32(index)`, `GetInt64`, `GetDouble`, etc. — Little-endian element accessors.

### Streaming I/O (`ArrowStreamWriter` & `ArrowStreamReader`)

```csharp
using (var writer = new ArrowStreamWriter(stream, leaveOpen: true))
{
    writer.WriteSchema(schema);
    writer.WriteRecordBatch(batch);
}

using var reader = new ArrowStreamReader(stream);
ArrowSchema schemaOut = reader.ReadSchema();
// Call reader.ReadNextRecordBatch() in a loop while reader.HasMoreBatches
```

Static `ArrowStreamWriter.WriteSchema(IBufferWriter<byte>, ArrowSchema)` also supports `IBufferWriter<byte>` targets.

---

## 3. FastLanes SIMD Bit-Unpacking (`Glacier.Formats.Encoding`)

`FastLanesBitUnpacker` unpacks bit-packed integers across 16-lane 32-bit (`1..32`-bit width) and 8-lane 64-bit (`1..64`-bit width) vectors:

```csharp
using Glacier.Formats.Encoding;

Span<uint> output16 = stackalloc uint[16];
FastLanesBitUnpacker.Unpack16(packedBytes, output16, bitWidth: 5);

// Instance API implementing IFastLanesBitUnpacker with optional bit/lane offset:
FastLanesBitUnpacker.Default.Unpack16Lanes(packedBytes, output16, bitWidth: 5, laneOffset: 16);
```

For general Parquet RLE/bit-packed streams, `Glacier.Formats.Parquet.VectorizedBitUnpacker` exposes vectorized helpers for page decoding.

---

## 4. Castagnoli CRC-32C (`Glacier.Formats.Hashing`)

`Crc32c` computes hardware-accelerated CRC-32C (polynomial `0x82F63B78`) checksums:

```csharp
using Glacier.Formats.Hashing;

uint crc = Crc32c.Compute(buffer);

// Incremental hashing across chunks:
uint state = 0xFFFFFFFF;
state = Crc32c.Update(state, chunk1);
state = Crc32c.Update(state, chunk2);
uint finalCrc = state ^ 0xFFFFFFFF;
```
