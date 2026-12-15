using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Encoding;
using Glacier.Formats.Hashing;
using Glacier.Formats.Parquet;

var idField = new ArrowField("id", ArrowType.Int32, isNullable: false);
var scoreField = new ArrowField("score", ArrowType.Double, isNullable: false);
var schema = new ArrowSchema([idField, scoreField]);

int[] ids = [10, 20, 30, 40, 50, 60, 70, 80];
double[] scores = [98.5, 87.25, 91.0, 99.75, 84.5, 92.25, 88.0, 95.5];

var idCol = new ArrowColumn(idField, ids.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(ids.AsSpan()).ToArray());
var scoreCol = new ArrowColumn(scoreField, scores.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(scores.AsSpan()).ToArray());

var batch = new ArrowRecordBatch(schema, ids.Length, [idCol, scoreCol]);

// 1. Parquet v1 Snappy round-trip (v1.0.1 API)
byte[] parquetV1Bytes = ParquetWriter.WriteToBytes(batch, CompressionCodec.Snappy);
ArrowRecordBatch parquetV1Decoded = ParquetReader.ReadBytes(parquetV1Bytes);
uint crc = Crc32c.Compute(parquetV1Bytes);
ulong xx = XxHash64.Compute(parquetV1Bytes);

// 2. Parquet v2 (Zstd + DataPageV2 + DeltaBinaryPacked + ByteStreamSplit + PageIndex + BloomFilter + Predicate Pushdown)
var pqV2Opts = new ParquetWriteOptions
{
    Codec = CompressionCodec.Zstd,
    PageVersion = ParquetPageVersion.V2,
    Encoding = ParquetColumnEncodingStrategy.DeltaBinaryPacked,
    ColumnEncodings = new Dictionary<string, ParquetColumnEncodingStrategy>
    {
        ["score"] = ParquetColumnEncodingStrategy.ByteStreamSplit
    },
    MaxPageRows = 4,
    RowGroupSize = 4,
    WritePageIndex = true,
    WriteBloomFilters = true
};
byte[] parquetV2Bytes = ParquetWriter.WriteToBytes(batch, pqV2Opts);
using (var inspectMs = new MemoryStream(parquetV2Bytes, writable: false))
{
    ParquetFileMetadataInfo meta = ParquetReader.InspectMetadata(inspectMs);
    if (meta.RowGroupCount != 2 || meta.TotalRows != ids.Length)
    {
        Console.Error.WriteLine("Parquet v2 metadata mismatch.");
        return 1;
    }
}

ArrowRecordBatch pruned = ParquetReader.ReadBytes(parquetV2Bytes, new ParquetReadOptions
{
    Columns = ["id", "score"],
    Predicate = ParquetPredicate.Eq("id", ParquetValue.FromInt32(70)),
    UsePageIndex = true,
    UseBloomFilters = true
});
if (pruned.RowCount == 0)
{
    Console.Error.WriteLine("Parquet v2 predicate pruning returned 0 rows unexpectedly.");
    return 1;
}

// 3. Nested List<Int32> Parquet round-trip
var itemField = new ArrowField("item", ArrowType.Int32, isNullable: false);
var tagsField = ArrowField.List("tags", itemField, isNullable: false);
var nestedSchema = new ArrowSchema([tagsField]);
int[] offsets = [0, 2, 3];
int[] tagValues = [101, 102, 201];
var itemsCol = new ArrowColumn(itemField, tagValues.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(tagValues.AsSpan()).ToArray());
var tagsCol = new ArrowColumn(tagsField, 2, 0, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty, [itemsCol]);
byte[] nestedPq = ParquetWriter.WriteToBytes(new ArrowRecordBatch(nestedSchema, 2, [tagsCol]), pqV2Opts);
ArrowRecordBatch nestedDecoded = ParquetReader.ReadBytes(nestedPq);
(int start0, int len0) = nestedDecoded.Column(0).GetListRange(0);
if (start0 != 0 || len0 != 2)
{
    Console.Error.WriteLine("Nested Parquet List mismatch.");
    return 1;
}

// 4. Compact Columnar IPC v2 (LZ4 Frame) round-trip
using var ipcStream = new MemoryStream();
using (var writer = new ArrowStreamWriter(ipcStream, new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Lz4Frame }, leaveOpen: true))
{
    writer.WriteSchema(schema);
    writer.WriteRecordBatch(batch);
    writer.WriteEndOfStream();
}

ipcStream.Position = 0;
using var reader = new ArrowStreamReader(ipcStream);
ArrowSchema ipcSchema = reader.ReadSchema();
ArrowRecordBatch? ipcDecoded = reader.ReadNextRecordBatch();

// 5. Standard Apache Arrow ARROW1 IPC file (Zstd) round-trip
byte[] arrowFileBytes = ApacheArrowIpcWriter.WriteFileToBytes(schema, [batch], new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Zstd });
IReadOnlyList<ArrowRecordBatch> arrowBatches = ApacheArrowIpcReader.ReadBytes(arrowFileBytes);

if (ipcDecoded is null || parquetV1Decoded.RowCount != ids.Length || ipcDecoded.RowCount != ids.Length ||
    arrowBatches.Count != 1 || arrowBatches[0].RowCount != ids.Length)
{
    Console.Error.WriteLine("Round-trip row count mismatch.");
    return 1;
}

for (int i = 0; i < ids.Length; i++)
{
    int pId = parquetV1Decoded.Columns[0].GetInt32(i);
    double pScore = parquetV1Decoded.Columns[1].GetDouble(i);
    int iId = ipcDecoded.Columns[0].GetInt32(i);
    double iScore = ipcDecoded.Columns[1].GetDouble(i);
    int aId = arrowBatches[0].Columns[0].GetInt32(i);
    double aScore = arrowBatches[0].Columns[1].GetDouble(i);

    if (pId != ids[i] || iId != ids[i] || aId != ids[i] || pScore != scores[i] || iScore != scores[i] || aScore != scores[i])
    {
        Console.Error.WriteLine($"Value mismatch at row {i}.");
        return 1;
    }
}

// 6. FastLanes 21-bit & 45-bit SIMD bit-unpacking smoke check
Span<byte> packed21 = stackalloc byte[42];
packed21.Fill(0x5A);
Span<uint> unpacked21 = stackalloc uint[16];
FastLanesBitUnpacker.Unpack16(packed21, unpacked21, 21);

Span<byte> packed45 = stackalloc byte[45];
packed45.Fill(0x3C);
Span<ulong> unpacked45 = stackalloc ulong[8];
FastLanesBitUnpacker.Unpack8Lanes64(packed45, unpacked45, 45);

Console.WriteLine($"Parquet v1 (Snappy): {parquetV1Bytes.Length} B, CRC-32C=0x{crc:X8}, XxHash64=0x{xx:X16}");
Console.WriteLine($"Parquet v2 (Zstd+Delta+BSS+Bloom+PageIndex): {parquetV2Bytes.Length} B, pruned RG rows={pruned.RowCount}, nested list[0] len={len0}");
Console.WriteLine($"Compact IPC v2 (LZ4): {ipcStream.Length} B, {ipcSchema.Fields.Count} cols verified");
Console.WriteLine($"Apache Arrow ARROW1 (Zstd): {arrowFileBytes.Length} B, {arrowBatches[0].RowCount} rows verified");
Console.WriteLine($"FastLanes SIMD: 21-bit[0]={unpacked21[0]}, 45-bit[0]={unpacked45[0]}");
return 0;
