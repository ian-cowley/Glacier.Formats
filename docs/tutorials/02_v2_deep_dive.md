# Tutorial 02: Glacier.Formats v2.0.0 Deep Dive

`Glacier.Formats` `2.0.0` moves beyond basic byte framing to full Parquet v2 page pruning, standard Apache Arrow `ARROW1` IPC, and FastLanes SIMD bit-unpacking. This guide builds a pruning-aware pipeline, inspects footer offsets, and highlights the silent performance traps that turn fast scans back into full-table reads.

## 1. Parquet v2 Encodings, Page Indexes, and Bloom Filters

Parquet v1 writes one giant page per row group unless configured otherwise, which leaves `ParquetReader` scanning rows it could have skipped. Set `ParquetPageVersion.V2` with `MaxPageRows`, `WritePageIndex`, and `WriteBloomFilters` so `ParquetReader` prunes both row groups and individual pages before decompression starts.

```csharp
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;

var schema = new ArrowSchema([
    new ArrowField("event_id", ArrowType.Int32, isNullable: false),
    new ArrowField("sensor_val", ArrowType.Double, isNullable: false),
    new ArrowField("region", ArrowType.Utf8, isNullable: false)
]);

int[] ids = [10, 20, 30, 40, 110, 120, 130, 140];
double[] vals = [1.01, 1.02, 1.04, 1.08, 2.50, 2.51, 2.55, 2.60];

var batch = new ArrowRecordBatch(schema, ids.Length, [
    new ArrowColumn(schema.GetField(0), ids.Length, 0, default, default, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
    new ArrowColumn(schema.GetField(1), vals.Length, 0, default, default, MemoryMarshal.AsBytes(vals.AsSpan()).ToArray()),
    ArrowColumn.FromStrings(schema.GetField(2), ["eu", "eu", "us", "us", "ap", "ap", "eu", "us"])
]);

var writeOptions = new ParquetWriteOptions
{
    Codec = CompressionCodec.Zstd,
    PageVersion = ParquetPageVersion.V2,
    Encoding = ParquetColumnEncodingStrategy.DeltaBinaryPacked,
    ColumnEncodings = new Dictionary<string, ParquetColumnEncodingStrategy>
    {
        ["sensor_val"] = ParquetColumnEncodingStrategy.ByteStreamSplit,
        ["region"] = ParquetColumnEncodingStrategy.Dictionary
    },
    MaxPageRows = 4,
    RowGroupSize = 4,
    WriteStatistics = true,
    WritePageIndex = true,
    WriteBloomFilters = true,
    BloomFilterFpp = 0.01
};

byte[] parquetBytes = ParquetWriter.WriteToBytes(batch, writeOptions);
```

Notice how each column takes the encoding suited to its distribution: `DeltaBinaryPacked` for monotonic integers, `ByteStreamSplit` for smooth IEEE-754 floats (Zstd likes grouped exponent bytes almost as much as storage budgets do), and `Dictionary` for low-cardinality strings.

## 2. Composing `ParquetPredicate` Pushdowns & Checking Pruning

When an equality filter lands inside a row group's `[min, max]` range, min-max statistics alone cannot skip the block. Split Block Bloom Filters (`WriteBloomFilters = true` + `UseBloomFilters = true`) catch those interior misses using AVX2 `Avx.TestC` probes over 256-bit XXH64 blocks.

```csharp
// Row group 0 has ids [10..40]; row group 1 has [110..140].
// Querying event_id == 25 sits inside [10, 40], so min/max stats pass,
// while the Bloom filter drops row group 0 without reading a single page.
ArrowRecordBatch miss = ParquetReader.ReadBytes(parquetBytes, new ParquetReadOptions
{
    Columns = ["event_id", "sensor_val"],
    Predicate = ParquetPredicate.And(
        ParquetPredicate.Eq("event_id", ParquetValue.FromInt32(25)),
        ParquetPredicate.Between("sensor_val", ParquetValue.FromDouble(0.0), ParquetValue.FromDouble(3.0))),
    UsePageIndex = true,
    UseBloomFilters = true
});
// miss.RowCount == 0
```

You can also verify written metadata directly via `ParquetReader.InspectMetadata`, `ReadColumnIndex`, `ReadOffsetIndex`, and `ReadBloomFilter` before deploying a schema change:

```csharp
using var ms = new MemoryStream(parquetBytes, writable: false);
ParquetFileMetadataInfo info = ParquetReader.InspectMetadata(ms);
ColumnChunk idChunk = info.FileMetaData.RowGroups[0].Columns[0];

ColumnIndex? colIndex = ParquetReader.ReadColumnIndex(ms, idChunk);
ParquetBloomFilter? bloom = ParquetReader.ReadBloomFilter(ms, idChunk);
bool maybe25 = bloom?.MightContainInt32(25) ?? true; // false -> guaranteed absent
```

## 3. Standard Apache Arrow `ARROW1` IPC vs Compact `GARR`

`Glacier.Formats 2.0.0` keeps two distinct IPC formats for two distinct jobs:

| Wire Format | Writer / Reader | Compression | Interop Target |
| :--- | :--- | :--- | :--- |
| Standard Apache Arrow (`ARROW1` / FlatBuffers) | `ApacheArrowIpcWriter` / `ApacheArrowIpcReader` | `ArrowIpcCompressionCodec.Lz4Frame` or `Zstd` | PyArrow, Polars, DuckDB, Spark |
| Glacier Compact Columnar (`GARR`) | `ArrowStreamWriter` / `ArrowStreamReader` | `ArrowIpcOptions` (`Lz4Frame`, `Zstd`) | Native `.NET` zero-alloc IPC |

```csharp
byte[] arrowFile = ApacheArrowIpcWriter.WriteFileToBytes(
    schema,
    [batch],
    new ArrowIpcOptions
    {
        Compression = ArrowIpcCompressionCodec.Zstd,
        ZstdCompressionLevel = 3,
        MinSpaceSavings = 0.05
    });

IReadOnlyList<ArrowRecordBatch> batches = ApacheArrowIpcReader.ReadBytes(arrowFile);
```

Set `MinSpaceSavings` above `0` when feeding incompressible random embeddings. Otherwise the writer spends CPU compressing buffers that come out larger than raw bytes, a classic "faster on paper, slower in prod" surprise.

## 4. FastLanes SIMD Bit-Unpacking & Hardware Checksums

When decoding custom integer bit-packed payloads, call `FastLanesBitUnpacker.Unpack16` (`16 x uint32`) or `Unpack8Lanes64` (`8 x ulong`) rather than scalar bit-shifts. Both dispatch automatically across `Avx512F`, `Avx2`, and scalar fallbacks. For storage integrity, `Crc32c.Compute` and `XxHash64.Compute` run on hardware CRC32/hash paths with zero heap allocation.

## 5. Debugging Pitfalls

- **Row-group size left at `0` on a 10M-row batch:** Setting `RowGroupSize = 0` emits one monolithic row group, so neither row-group stats nor Bloom filters can skip anything. Set `RowGroupSize` and `MaxPageRows` explicitly on write.
- **Unprojected predicate column surprise:** `ParquetReader` automatically loads columns referenced by `Predicate` during pruning even if `Columns` omits them, then strips unrequested columns from the returned `ArrowRecordBatch`.
- **Stream vs `ARROW1` file confusion:** `ApacheArrowIpcWriter.WriteStream` omits the `ARROW1` header/footer; `ApacheArrowIpcReader.Read` handles both, while external tools expecting random-access Arrow files require `WriteFile` or `WriteFileToBytes`.
- **Null-value type mismatch:** Writing `ParquetPredicate.Eq("id", ParquetValue.FromInt64(10))` against an `Int32` column works via widening in `ParquetValue.CompareTo`, while Bloom filter probes hash `ToPlainBytes()` of the literal's exact width. Match `ParquetValue.FromInt32` to `Int32` columns so Bloom filters stay active.

## Next Step

Run the full release verification suite and confirm zero analyzer warnings across `Glacier.Formats`:

```powershell
dotnet test Glacier.Formats.slnx -c Release -p:NuGetAudit=false
```
