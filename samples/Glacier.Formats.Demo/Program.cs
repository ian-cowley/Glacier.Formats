using System;
using System.IO;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Hashing;
using Glacier.Formats.Parquet;

var idField = new ArrowField("id", ArrowType.Int32, isNullable: false);
var scoreField = new ArrowField("score", ArrowType.Double, isNullable: false);
var schema = new ArrowSchema([idField, scoreField]);

int[] ids = [10, 20, 30, 40];
double[] scores = [98.5, 87.25, 91.0, 99.75];

var idCol = new ArrowColumn(idField, ids.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(ids.AsSpan()).ToArray());
var scoreCol = new ArrowColumn(scoreField, scores.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(scores.AsSpan()).ToArray());

var batch = new ArrowRecordBatch(schema, ids.Length, [idCol, scoreCol]);

// 1. Parquet v1 Snappy round-trip in memory
byte[] parquetBytes = ParquetWriter.WriteToBytes(batch, CompressionCodec.Snappy);
ArrowRecordBatch parquetDecoded = ParquetReader.ReadBytes(parquetBytes);
uint crc = Crc32c.Compute(parquetBytes);

// 2. Compact Columnar IPC v1 round-trip in memory
using var ipcStream = new MemoryStream();
using (var writer = new ArrowStreamWriter(ipcStream, leaveOpen: true))
{
    writer.WriteSchema(schema);
    writer.WriteRecordBatch(batch);
}

ipcStream.Position = 0;
using var reader = new ArrowStreamReader(ipcStream);
ArrowSchema ipcSchema = reader.ReadSchema();
ArrowRecordBatch? ipcDecoded = reader.ReadNextRecordBatch();

if (ipcDecoded is null || parquetDecoded.RowCount != ids.Length || ipcDecoded.RowCount != ids.Length)
{
    Console.Error.WriteLine("Round-trip row count mismatch.");
    return 1;
}

for (int i = 0; i < ids.Length; i++)
{
    int pId = parquetDecoded.Columns[0].GetInt32(i);
    double pScore = parquetDecoded.Columns[1].GetDouble(i);
    int iId = ipcDecoded.Columns[0].GetInt32(i);
    double iScore = ipcDecoded.Columns[1].GetDouble(i);

    if (pId != ids[i] || iId != ids[i] || pScore != scores[i] || iScore != scores[i])
    {
        Console.Error.WriteLine($"Value mismatch at row {i}.");
        return 1;
    }
}

Console.WriteLine($"Parquet v1 (Snappy): {parquetBytes.Length} B, {parquetDecoded.RowCount} rows, CRC-32C=0x{crc:X8}");
Console.WriteLine($"Compact IPC v1: {ipcStream.Length} B, {ipcSchema.Fields.Count} cols, {ipcDecoded.RowCount} rows verified exact.");
return 0;
