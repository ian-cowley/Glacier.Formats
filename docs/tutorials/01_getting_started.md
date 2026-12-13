# Tutorial 01: Getting Started with Glacier.Formats

This tutorial shows how to build an `ArrowRecordBatch` in pure C#, write and read it as Snappy-compressed Parquet v1, stream it over Glacier Compact IPC v1, and verify checksums with `Crc32c`.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

## Step 1: Create a Project and Install Glacier.Formats

```bash
dotnet new console -n FormatsQuickstart
cd FormatsQuickstart
dotnet add package Glacier.Formats
```

If developing against a local repository clone:

```bash
dotnet add reference ../Glacier.Formats/src/Glacier.Formats/Glacier.Formats.csproj
```

## Step 2: Write and Read a Parquet File

Build an `ArrowSchema` and `ArrowColumn` from contiguous unmanaged-layout bytes, then round-trip through `ParquetWriter` and `ParquetReader`:

```csharp
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;

var idField = new ArrowField("id", ArrowType.Int32, isNullable: false);
var scoreField = new ArrowField("score", ArrowType.Double, isNullable: false);
var schema = new ArrowSchema([idField, scoreField]);

int[] ids = [1, 2, 3, 4];
double[] scores = [98.5, 87.25, 91.0, 99.75];

var idCol = new ArrowColumn(idField, ids.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(ids.AsSpan()).ToArray());
var scoreCol = new ArrowColumn(scoreField, scores.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
    MemoryMarshal.AsBytes(scores.AsSpan()).ToArray());

var batch = new ArrowRecordBatch(schema, ids.Length, [idCol, scoreCol]);
ParquetWriter.WriteFile("scores.parquet", batch, CompressionCodec.Snappy);

ArrowRecordBatch loaded = ParquetReader.ReadFile("scores.parquet");
Console.WriteLine($"Loaded {loaded.RowCount} rows, first score = {loaded.Columns[1].GetDouble(0)}");
```

## Step 3: Stream Compact Columnar IPC v1 and Compute CRC-32C

For fast in-process or local disk IPC between Glacier libraries, stream via `ArrowStreamWriter` and `ArrowStreamReader`:

```csharp
using Glacier.Formats.Hashing;

using var ms = new MemoryStream();
using (var writer = new ArrowStreamWriter(ms, leaveOpen: true))
{
    writer.WriteSchema(schema);
    writer.WriteRecordBatch(batch);
}

byte[] frame = ms.ToArray();
uint crc = Crc32c.Compute(frame);

ms.Position = 0;
using var reader = new ArrowStreamReader(ms);
ArrowSchema readSchema = reader.ReadSchema();
Console.WriteLine($"Streamed {readSchema.Fields.Count} columns ({frame.Length} bytes, CRC-32C 0x{crc:X8})");
```

Note that Glacier Compact Columnar IPC v1 uses a compact fixed header layout and is not wire-compatible with Apache Arrow FlatBuffers IPC; use Parquet for cross-tool interchange. You can also run the bundled round-trip demo directly via `dotnet run --project samples/Glacier.Formats.Demo/Glacier.Formats.Demo.csproj -c Release`.

## Next Steps

- Read the [User Manual](../manual.md) for nullable RLE columns, `SnappyCodec`, and `FastLanesBitUnpacker`.
- Inspect [Architecture](../architecture.md) for exact IPC message header byte offsets and SIMD dispatch paths.
