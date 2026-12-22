# Tutorial 01: Getting Started with Glacier.Formats (`v2.1.0`)

This walkthrough constructs an `ArrowRecordBatch`, writes and prunes a Parquet v2 file (`Zstd` + `DATA_PAGE_V2` + `DELTA_BINARY_PACKED` + `BYTE_STREAM_SPLIT` + Bloom filter), exchanges data over standard Apache Arrow `ARROW1` IPC, and runs FastLanes SIMD bit-unpacking.

## Step 1: Add the Package

```xml
<ItemGroup>
  <PackageReference Include="Glacier.Formats" Version="2.1.0" />
</ItemGroup>
```

## Step 2: Build an `ArrowRecordBatch`

```csharp
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Encoding;
using Glacier.Formats.Hashing;
using Glacier.Formats.Parquet;

var schema = new ArrowSchema([
    new ArrowField("id", ArrowType.Int32, isNullable: false),
    new ArrowField("score", ArrowType.Double, isNullable: false)
]);

int[] ids = [10, 20, 30, 40, 50, 60, 70, 80];
double[] scores = [98.5, 87.25, 91.0, 99.75, 84.5, 92.25, 88.0, 95.5];

var batch = new ArrowRecordBatch(schema, ids.Length, [
    new ArrowColumn(schema.GetField(0), ids.Length, 0, default, default, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
    new ArrowColumn(schema.GetField(1), scores.Length, 0, default, default, MemoryMarshal.AsBytes(scores.AsSpan()).ToArray())
]);
```

## Step 3: Write Parquet v2 with Encodings, Page Index & Bloom Filters

```csharp
var writeOptions = new ParquetWriteOptions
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

byte[] parquetBytes = ParquetWriter.WriteToBytes(batch, writeOptions);
```

## Step 4: Inspect Footer & Prune with `ParquetReadOptions`

```csharp
ArrowRecordBatch filtered = ParquetReader.ReadBytes(parquetBytes, new ParquetReadOptions
{
    Columns = ["id", "score"],
    Predicate = ParquetPredicate.Eq("id", ParquetValue.FromInt32(70)),
    UsePageIndex = true,
    UseBloomFilters = true
});
```

## Step 5: Round-Trip Standard Apache Arrow `ARROW1` IPC

```csharp
byte[] arrowFile = ApacheArrowIpcWriter.WriteFileToBytes(
    schema,
    [batch],
    new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Zstd });

IReadOnlyList<ArrowRecordBatch> decoded = ApacheArrowIpcReader.ReadBytes(arrowFile);
```

## Step 6: Run the Repository Sample (JIT or Native AOT)

```powershell
dotnet run --project samples/Glacier.Formats.Demo/Glacier.Formats.Demo.csproj -c Release -p:NuGetAudit=false
```

## Next Steps

- Continue to [Tutorial 02: Glacier.Formats v2.0.0 Deep Dive](02_v2_deep_dive.md) for Parquet v2 page/Bloom pruning, `ARROW1` vs `GARR` IPC, and FastLanes SIMD unpacking.
