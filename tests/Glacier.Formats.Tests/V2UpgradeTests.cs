namespace Glacier.Formats.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Glacier.Formats.Arrow;
using Glacier.Formats.Encoding;
using Glacier.Formats.Hashing;
using Glacier.Formats.Parquet;
using Glacier.Formats.Parquet.Encodings;
using global::Parquet;
using global::Parquet.Schema;
using Xunit;

using ArrowNetField = Apache.Arrow.Field;
using ArrowNetRecordBatch = Apache.Arrow.RecordBatch;
using ArrowNetSchema = Apache.Arrow.Schema;
using ArrowNetStringArray = Apache.Arrow.StringArray;
using ArrowNetInt32Array = Apache.Arrow.Int32Array;
using ArrowNetDoubleArray = Apache.Arrow.DoubleArray;
using ArrowNetStreamReader = Apache.Arrow.Ipc.ArrowStreamReader;
using ArrowNetStreamWriter = Apache.Arrow.Ipc.ArrowStreamWriter;
using ArrowNetFileReader = Apache.Arrow.Ipc.ArrowFileReader;
using ArrowNetFileWriter = Apache.Arrow.Ipc.ArrowFileWriter;

using GlacierParquetReader = Glacier.Formats.Parquet.ParquetReader;
using GlacierParquetWriter = Glacier.Formats.Parquet.ParquetWriter;
using GlacierArrowStreamReader = Glacier.Formats.Arrow.ArrowStreamReader;
using GlacierArrowStreamWriter = Glacier.Formats.Arrow.ArrowStreamWriter;
using GlacierArrowRecordBatch = Glacier.Formats.Arrow.ArrowRecordBatch;
using GlacierArrowSchema = Glacier.Formats.Arrow.ArrowSchema;
using GlacierArrowField = Glacier.Formats.Arrow.ArrowField;
using GlacierArrowColumn = Glacier.Formats.Arrow.ArrowColumn;
using GlacierArrowType = Glacier.Formats.Arrow.ArrowType;

public class V2UpgradeTests
{
    private static GlacierArrowRecordBatch MakeFlatMixedBatch(int rowCount, int seedOffset = 0, bool nullable = true)
    {
        var schema = new GlacierArrowSchema([
            new GlacierArrowField("id", GlacierArrowType.Int32, isNullable: false),
            new GlacierArrowField("ts", GlacierArrowType.Int64, isNullable: nullable),
            new GlacierArrowField("ratio", GlacierArrowType.Float, isNullable: nullable),
            new GlacierArrowField("score", GlacierArrowType.Double, isNullable: false),
            new GlacierArrowField("label", GlacierArrowType.Utf8, isNullable: nullable),
            new GlacierArrowField("active", GlacierArrowType.Boolean, isNullable: nullable)
        ]);

        int[] ids = new int[rowCount];
        long[] ts = new long[rowCount];
        float[] ratios = new float[rowCount];
        double[] scores = new double[rowCount];
        byte[] tsNull = new byte[(rowCount + 7) >> 3];
        byte[] fNull = new byte[(rowCount + 7) >> 3];
        byte[] sNull = new byte[(rowCount + 7) >> 3];
        byte[] bNull = new byte[(rowCount + 7) >> 3];
        byte[] bools = new byte[(rowCount + 7) >> 3];
        int tsNullCnt = 0, fNullCnt = 0, sNullCnt = 0, bNullCnt = 0;

        int[] offsets = new int[rowCount + 1];
        using var strMs = new MemoryStream();

        for (int i = 0; i < rowCount; i++)
        {
            int v = seedOffset + i;
            ids[i] = v * 17 - 500;
            scores[i] = Math.Sin(v * 0.1) * 100.0 + v;

            bool isNull = nullable && (i % 7 == 2);
            if (!isNull)
            {
                tsNull[i >> 3] |= (byte)(1 << (i & 7));
                fNull[i >> 3] |= (byte)(1 << (i & 7));
                sNull[i >> 3] |= (byte)(1 << (i & 7));
                bNull[i >> 3] |= (byte)(1 << (i & 7));

                ts[i] = 1_700_000_000_000L + v * 1000L;
                ratios[i] = (v % 11) * 0.5f;
                if ((v & 1) == 0) bools[i >> 3] |= (byte)(1 << (i & 7));

                offsets[i] = (int)strMs.Position;
                string prefix = (v % 4) switch
                {
                    0 => "region/us-east/",
                    1 => "region/us-west/",
                    2 => "region/eu-central/",
                    _ => "region/ap-south/"
                };
                strMs.Write(Encoding.UTF8.GetBytes($"{prefix}item_{v % 19}"));
            }
            else
            {
                tsNullCnt++; fNullCnt++; sNullCnt++; bNullCnt++;
                offsets[i] = (int)strMs.Position;
            }
        }
        offsets[rowCount] = (int)strMs.Position;

        return new GlacierArrowRecordBatch(schema, rowCount, [
            new GlacierArrowColumn(schema.GetField(0), rowCount, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
            new GlacierArrowColumn(schema.GetField(1), rowCount, tsNullCnt, nullable && tsNullCnt > 0 ? tsNull : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ts.AsSpan()).ToArray()),
            new GlacierArrowColumn(schema.GetField(2), rowCount, fNullCnt, nullable && fNullCnt > 0 ? fNull : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ratios.AsSpan()).ToArray()),
            new GlacierArrowColumn(schema.GetField(3), rowCount, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(scores.AsSpan()).ToArray()),
            new GlacierArrowColumn(schema.GetField(4), rowCount, sNullCnt, nullable && sNullCnt > 0 ? sNull : ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(), strMs.ToArray()),
            new GlacierArrowColumn(schema.GetField(5), rowCount, bNullCnt, nullable && bNullCnt > 0 ? bNull : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, bools)
        ]);
    }

    private static void AssertBatchEqual(GlacierArrowRecordBatch expected, GlacierArrowRecordBatch actual)
    {
        Assert.Equal(expected.RowCount, actual.RowCount);
        Assert.Equal(expected.ColumnCount, actual.ColumnCount);
        for (int c = 0; c < expected.ColumnCount; c++)
        {
            var eCol = expected.Column(c);
            var aCol = actual.Column(c);
            Assert.Equal(eCol.Length, aCol.Length);
            Assert.Equal(eCol.NullCount, aCol.NullCount);
            for (int r = 0; r < expected.RowCount; r++)
            {
                bool eNull = eCol.IsNull(r);
                Assert.Equal(eNull, aCol.IsNull(r));
                if (eNull) continue;

                switch (eCol.Field.DataType.Id)
                {
                    case Glacier.Formats.Arrow.ArrowTypeId.Boolean: Assert.Equal(eCol.GetBoolean(r), aCol.GetBoolean(r)); break;
                    case Glacier.Formats.Arrow.ArrowTypeId.Int32: Assert.Equal(eCol.GetInt32(r), aCol.GetInt32(r)); break;
                    case Glacier.Formats.Arrow.ArrowTypeId.Int64: Assert.Equal(eCol.GetInt64(r), aCol.GetInt64(r)); break;
                    case Glacier.Formats.Arrow.ArrowTypeId.Float: Assert.Equal(eCol.GetFloat(r), aCol.GetFloat(r)); break;
                    case Glacier.Formats.Arrow.ArrowTypeId.Double: Assert.Equal(eCol.GetDouble(r), aCol.GetDouble(r)); break;
                    case Glacier.Formats.Arrow.ArrowTypeId.Utf8: Assert.Equal(eCol.GetString(r), aCol.GetString(r)); break;
                    case Glacier.Formats.Arrow.ArrowTypeId.Binary: Assert.True(eCol.GetBytes(r).SequenceEqual(aCol.GetBytes(r))); break;
                    case Glacier.Formats.Arrow.ArrowTypeId.FixedSizeBinary: Assert.True(eCol.GetFixedBytes(r).SequenceEqual(aCol.GetFixedBytes(r))); break;
                }
            }
        }
    }

    [Theory]
    [InlineData(CompressionCodec.Uncompressed)]
    [InlineData(CompressionCodec.Snappy)]
    [InlineData(CompressionCodec.Gzip)]
    [InlineData(CompressionCodec.Brotli)]
    [InlineData(CompressionCodec.Lz4)]
    [InlineData(CompressionCodec.Lz4Raw)]
    [InlineData(CompressionCodec.Zstd)]
    public void Parquet_AllCompressionCodecs_V1AndV2_Roundtrip(CompressionCodec codec)
    {
        var batch = MakeFlatMixedBatch(200, nullable: true);
        foreach (var pageVer in new[] { ParquetPageVersion.V1, ParquetPageVersion.V2 })
        {
            var opts = new ParquetWriteOptions
            {
                Codec = codec,
                PageVersion = pageVer,
                Encoding = ParquetColumnEncodingStrategy.Auto,
                MaxPageRows = 70
            };
            byte[] bytes = GlacierParquetWriter.WriteToBytes(batch, opts);
            var read = GlacierParquetReader.ReadBytes(bytes);
            AssertBatchEqual(batch, read);
        }
    }

    [Theory]
    [InlineData(ParquetColumnEncodingStrategy.Plain)]
    [InlineData(ParquetColumnEncodingStrategy.Dictionary)]
    [InlineData(ParquetColumnEncodingStrategy.DeltaBinaryPacked)]
    [InlineData(ParquetColumnEncodingStrategy.DeltaLengthByteArray)]
    [InlineData(ParquetColumnEncodingStrategy.DeltaByteArray)]
    [InlineData(ParquetColumnEncodingStrategy.ByteStreamSplit)]
    public void Parquet_AllV2Encodings_RoundtripWithNullsAndMultiPage(ParquetColumnEncodingStrategy strategy)
    {
        var batch = MakeFlatMixedBatch(320, nullable: true);
        foreach (var pageVer in new[] { ParquetPageVersion.V1, ParquetPageVersion.V2 })
        {
            var opts = new ParquetWriteOptions
            {
                Codec = CompressionCodec.Zstd,
                PageVersion = pageVer,
                Encoding = strategy,
                MaxPageRows = 100
            };
            byte[] bytes = GlacierParquetWriter.WriteToBytes(batch, opts);
            var read = GlacierParquetReader.ReadBytes(bytes);
            AssertBatchEqual(batch, read);
        }
    }

    [Fact]
    public void DeltaBinaryPacked_EdgeCases_SingleZeroAndInt64LargeDeltas_Roundtrip()
    {
        int[] i32 = [0, -1, 1, int.MinValue / 4, int.MaxValue / 4, 42, 42, 42, -999999, 1000000];
        var writer = new PooledBufferWriter();
        DeltaBinaryPackedCodec.EncodeInt32(i32, writer);
        int[] dec32 = new int[i32.Length];
        Assert.Equal(i32.Length, DeltaBinaryPackedCodec.DecodeInt32(writer.WrittenSpan, dec32, out int consumed32));
        Assert.Equal(writer.WrittenCount, consumed32);
        Assert.Equal(i32, dec32);

        // 300 Int64 values with 40-bit+ swings
        long[] i64 = new long[300];
        for (int i = 0; i < i64.Length; i++)
        {
            i64[i] = ((long)(i % 5 == 0 ? -1 : 1) * i) << 34;
        }
        writer.Reset();
        DeltaBinaryPackedCodec.EncodeInt64(i64, writer);
        long[] dec64 = new long[i64.Length];
        Assert.Equal(i64.Length, DeltaBinaryPackedCodec.DecodeInt64(writer.WrittenSpan, dec64, out int consumed64));
        Assert.Equal(writer.WrittenCount, consumed64);
        Assert.Equal(i64, dec64);
        writer.Dispose();
    }

    [Fact]
    public void ByteStreamSplit_FixedSizeAndSimdLengths_Roundtrip()
    {
        foreach (int count in new[] { 1, 3, 16, 17, 63, 64, 129 })
        {
            double[] src = new double[count];
            for (int i = 0; i < count; i++) src[i] = (i - 10) * 3.1415926535;
            byte[] srcBytes = MemoryMarshal.AsBytes(src.AsSpan()).ToArray();
            byte[] split = new byte[srcBytes.Length];
            byte[] restored = new byte[srcBytes.Length];

            ByteStreamSplitCodec.Encode(srcBytes, 8, count, split);
            ByteStreamSplitCodec.Decode(split, 8, count, restored);
            Assert.Equal(srcBytes, restored);

            float[] fSrc = new float[count];
            for (int i = 0; i < count; i++) fSrc[i] = i * 1.25f;
            byte[] fBytes = MemoryMarshal.AsBytes(fSrc.AsSpan()).ToArray();
            byte[] fSplit = new byte[fBytes.Length];
            byte[] fRestored = new byte[fBytes.Length];
            ByteStreamSplitCodec.Encode(fBytes, 4, count, fSplit);
            ByteStreamSplitCodec.Decode(fSplit, 4, count, fRestored);
            Assert.Equal(fBytes, fRestored);
        }
    }

    [Fact]
    public void Parquet_NestedStructListMap_RoundtripAcrossMultipleRowGroups()
    {
        // Schema:
        // - id: Int32 (non-null)
        // - profile: Struct(age: Int32?, tag: Utf8?) (nullable struct!)
        // - scores: List<Int32?> (nullable list with empty, null, and null-element entries!)
        // - tags: Map<Utf8, Int32?> (nullable map!)
        var idField = new GlacierArrowField("id", GlacierArrowType.Int32, isNullable: false);
        var ageField = new GlacierArrowField("age", GlacierArrowType.Int32, isNullable: true);
        var tagField = new GlacierArrowField("tag", GlacierArrowType.Utf8, isNullable: true);
        var profileField = GlacierArrowField.Struct("profile", [ageField, tagField], isNullable: true);
        var elemField = new GlacierArrowField("element", GlacierArrowType.Int32, isNullable: true);
        var scoresField = GlacierArrowField.List("scores", elemField, isNullable: true);
        var mapKey = new GlacierArrowField("key", GlacierArrowType.Utf8, isNullable: false);
        var mapVal = new GlacierArrowField("value", GlacierArrowType.Int32, isNullable: true);
        var mapField = GlacierArrowField.Map("tags", mapKey, mapVal, isNullable: true);

        var schema = new GlacierArrowSchema([idField, profileField, scoresField, mapField]);

        // Row 0: id=1, profile={10, "a"}, scores=[100, null, 200], tags={"k1": 1, "k2": null}
        // Row 1: id=2, profile=null, scores=[], tags=null
        // Row 2: id=3, profile={null, "c"}, scores=null, tags={}
        // Row 3: id=4, profile={40, null}, scores=[999], tags={"k3": 3}
        int rows = 4;
        int[] ids = [1, 2, 3, 4];

        // Struct
        byte[] profNull = [0b0000_1101]; // row 1 null
        byte[] ageNull = [0b0000_1001]; // row 1,2 null
        int[] ages = [10, 0, 0, 40];
        byte[] tagNull = [0b0000_0101]; // row 1,3 null
        var tagCol = BuildUtf8Col(tagField, ["a", null, "c", null]);
        var profCol = new GlacierArrowColumn(profileField, rows, 1, profNull, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, [
            new GlacierArrowColumn(ageField, rows, 2, ageNull, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ages.AsSpan()).ToArray()),
            tagCol
        ]);

        // List<Int32?>: [100, null, 200], [], null, [999] -> 4 elements
        byte[] listNull = [0b0000_1011]; // row 2 null
        int[] listOff = [0, 3, 3, 3, 4];
        byte[] elemNull = [0b0000_1101]; // elem 1 null
        int[] elems = [100, 0, 200, 999];
        var elemCol = new GlacierArrowColumn(elemField, 4, 1, elemNull, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(elems.AsSpan()).ToArray());
        var scoresCol = new GlacierArrowColumn(scoresField, rows, 1, listNull, MemoryMarshal.AsBytes(listOff.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty, [elemCol]);

        // Map<Utf8, Int32?>: {"k1":1, "k2":null}, null, {}, {"k3":3} -> 3 entries
        byte[] mapNull = [0b0000_1101]; // row 1 null
        int[] mapOff = [0, 2, 2, 2, 3];
        var mKeyCol = BuildUtf8Col(mapKey, ["k1", "k2", "k3"]);
        byte[] mValNull = [0b0000_0101]; // entry 1 null
        int[] mVals = [1, 0, 3];
        var mValCol = new GlacierArrowColumn(mapVal, 3, 1, mValNull, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(mVals.AsSpan()).ToArray());
        var entriesField = mapField.Children[0];
        var entriesCol = new GlacierArrowColumn(entriesField, 3, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, [mKeyCol, mValCol]);
        var mapCol = new GlacierArrowColumn(mapField, rows, 1, mapNull, MemoryMarshal.AsBytes(mapOff.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty, [entriesCol]);

        var batch = new GlacierArrowRecordBatch(schema, rows, [
            new GlacierArrowColumn(idField, rows, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
            profCol,
            scoresCol,
            mapCol
        ]);

        // Test Slice on nested batch too
        var sliced = batch.Slice(1, 2);
        Assert.Equal(2, sliced.RowCount);
        Assert.True(sliced.Column(1).IsNull(0)); // Row 1
        Assert.False(sliced.Column(1).IsNull(1)); // Row 2
        Assert.Equal((0, 0), sliced.Column(2).GetListRange(0));
        Assert.True(sliced.Column(2).IsNull(1));

        var opts = new ParquetWriteOptions { Codec = CompressionCodec.Zstd, PageVersion = ParquetPageVersion.V2, RowGroupSize = 2 };
        byte[] parquet = GlacierParquetWriter.WriteToBytes(batch, opts);

        var read = GlacierParquetReader.ReadBytes(parquet);
        Assert.Equal(4, read.RowCount);

        // Verify Struct
        var rProf = read.Column(1);
        Assert.False(rProf.IsNull(0));
        Assert.True(rProf.IsNull(1));
        Assert.False(rProf.IsNull(2));
        Assert.Equal(10, rProf.Children[0].GetInt32(0));
        Assert.Equal("a", rProf.Children[1].GetString(0));
        Assert.True(rProf.Children[0].IsNull(2));
        Assert.Equal("c", rProf.Children[1].GetString(2));
        Assert.Equal(40, rProf.Children[0].GetInt32(3));
        Assert.True(rProf.Children[1].IsNull(3));

        // Verify List
        var rScores = read.Column(2);
        Assert.False(rScores.IsNull(0));
        Assert.Equal((0, 3), rScores.GetListRange(0));
        Assert.Equal(100, rScores.Children[0].GetInt32(0));
        Assert.True(rScores.Children[0].IsNull(1));
        Assert.Equal(200, rScores.Children[0].GetInt32(2));
        Assert.False(rScores.IsNull(1)); // empty list
        Assert.Equal((3, 0), rScores.GetListRange(1));
        Assert.True(rScores.IsNull(2)); // null list
        Assert.Equal((3, 1), rScores.GetListRange(3));
        Assert.Equal(999, rScores.Children[0].GetInt32(3));

        // Verify Map
        var rMap = read.Column(3);
        Assert.False(rMap.IsNull(0));
        Assert.Equal((0, 2), rMap.GetListRange(0));
        Assert.Equal("k1", rMap.Children[0].Children[0].GetString(0));
        Assert.Equal(1, rMap.Children[0].Children[1].GetInt32(0));
        Assert.Equal("k2", rMap.Children[0].Children[0].GetString(1));
        Assert.True(rMap.Children[0].Children[1].IsNull(1));
        Assert.True(rMap.IsNull(1));
        Assert.False(rMap.IsNull(2));
        Assert.Equal((2, 0), rMap.GetListRange(2));
        Assert.Equal((2, 1), rMap.GetListRange(3));
        Assert.Equal("k3", rMap.Children[0].Children[0].GetString(2));
        Assert.Equal(3, rMap.Children[0].Children[1].GetInt32(2));
    }

    [Fact]
    public void XxHash64_And_ParquetBloomFilter_ExactAndVectorized()
    {
        Assert.Equal(0xEF46DB3751D8E999UL, XxHash64.Compute(ReadOnlySpan<byte>.Empty, 0));
        Assert.Equal(0x44BC2CF5AD770999UL, XxHash64.Compute("abc"u8, 0));

        var bf = new ParquetBloomFilter(ParquetBloomFilter.OptimalNumBytes(2000, 0.01));
        for (int i = 0; i < 2000; i++)
        {
            bf.InsertInt32(i * 13);
        }
        for (int i = 0; i < 2000; i++)
        {
            Assert.True(bf.MightContainInt32(i * 13));
        }

        // Round-trip bitset
        byte[] bitset = new byte[bf.NumBytes];
        bf.WriteBitset(bitset);
        var bf2 = ParquetBloomFilter.FromBitset(bitset);

        int fp = 0;
        for (int i = 0; i < 2000; i++)
        {
            Assert.True(bf2.MightContainInt32(i * 13));
            if (bf2.MightContainInt32(i * 13 + 1)) fp++;
        }
        Assert.True(fp < 100, $"False positives too high: {fp}/2000");
    }

    [Fact]
    public void Parquet_Projection_RowGroupPruning_PageIndexPruning_And_BloomFilterPruning()
    {
        // 3 RowGroups: [0..99], [100..199], [200..299], each with MaxPageRows=50 (2 pages per RG!)
        var rg0 = MakeOrderedRangeBatch(0, 100);
        var rg1 = MakeOrderedRangeBatch(100, 100);
        var rg2 = MakeOrderedRangeBatch(200, 100);

        var wOpts = new ParquetWriteOptions
        {
            Codec = CompressionCodec.Lz4Raw,
            PageVersion = ParquetPageVersion.V2,
            MaxPageRows = 50,
            WriteStatistics = true,
            WritePageIndex = true,
            WriteBloomFilters = true
        };

        byte[] parquet = GlacierParquetWriter.WriteToBytes([rg0, rg1, rg2], wOpts);

        // 1. InspectMetadata without decoding pages
        var info = GlacierParquetReader.InspectMetadata(parquet);
        Assert.Equal(3, info.RowGroupCount);
        Assert.Equal(300, info.TotalRows);
        Assert.NotNull(info.FileMetaData.RowGroups[1].Columns[0].MetaData?.Statistics);
        Assert.NotNull(info.FileMetaData.RowGroups[1].Columns[0].MetaData?.BloomFilterOffset);
        Assert.NotNull(info.FileMetaData.RowGroups[1].Columns[0].ColumnIndexOffset);
        Assert.NotNull(info.FileMetaData.RowGroups[1].Columns[0].OffsetIndexOffset);

        // 2. Projection + Predicate: id == 175 -> prunes RG0 & RG2 (Stats + Bloom), and prunes page 0 of RG1 ([100..149]), returning only page 1 [150..199] (50 rows)!
        var rOpts = new ParquetReadOptions
        {
            Columns = ["tag"],
            Predicate = ParquetPredicate.Eq("id", ParquetValue.FromInt32(175)),
            UsePageIndex = true,
            UseBloomFilters = true
        };
        var pruned = GlacierParquetReader.ReadBytes(parquet, rOpts);
        Assert.Equal(1, pruned.ColumnCount);
        Assert.Equal("tag", pruned.Schema.GetField(0).Name);
        Assert.Equal(50, pruned.RowCount);
        Assert.Equal("row_150", pruned.Column(0).GetString(0));
        Assert.Equal("row_199", pruned.Column(0).GetString(49));

        // 3. Impossible value: Bloom filter or stats prune all row groups -> 0 rows
        var emptyRead = GlacierParquetReader.ReadBytes(parquet, new ParquetReadOptions
        {
            Predicate = ParquetPredicate.Eq("id", ParquetValue.FromInt32(9999))
        });
        Assert.Equal(0, emptyRead.RowCount);
    }

    [Fact]
    public async Task ParquetNet_Interop_Bidirectional_V2EncodingsAndCodecs()
    {
        // A. Glacier.Formats writes ZSTD + Dictionary + DeltaBinaryPacked + ByteStreamSplit -> Parquet.Net reads it
        var batch = MakeFlatMixedBatch(150, nullable: true);
        var wOpts = new ParquetWriteOptions
        {
            Codec = CompressionCodec.Zstd,
            PageVersion = ParquetPageVersion.V1,
            Encoding = ParquetColumnEncodingStrategy.Auto,
            ColumnEncodings = new Dictionary<string, ParquetColumnEncodingStrategy>
            {
                ["id"] = ParquetColumnEncodingStrategy.DeltaBinaryPacked,
                ["score"] = ParquetColumnEncodingStrategy.ByteStreamSplit
            }
        };
        byte[] bytes = GlacierParquetWriter.WriteToBytes(batch, wOpts);

        using (var ms = new MemoryStream(bytes, writable: false))
        await using (var pqNetReader = await global::Parquet.ParquetReader.CreateAsync(ms))
        {
            Assert.Equal(1, pqNetReader.RowGroupCount);
            using var rg = pqNetReader.OpenRowGroupReader(0);
            var fields = pqNetReader.Schema.GetDataFields();
            var idCol = new int[150];
            var scoreCol = new double[150];
            var labelCol = new string?[150];
            await rg.ReadAsync(fields[0], idCol.AsMemory());
            await rg.ReadAsync(fields[3], scoreCol.AsMemory());
            await rg.ReadAsync(fields[4], labelCol.AsMemory());

            for (int i = 0; i < 150; i++)
            {
                Assert.Equal(batch.Column(0).GetInt32(i), idCol[i]);
                Assert.Equal(batch.Column(3).GetDouble(i), scoreCol[i], 6);
                if (batch.Column(4).IsNull(i)) Assert.Null(labelCol[i]);
                else Assert.Equal(batch.Column(4).GetString(i), labelCol[i]);
            }
        }

        // B. Parquet.Net writes Zstd + RLE_DICTIONARY + DELTA_BINARY_PACKED -> Glacier.Formats reads it
        var fId = new DataField<int>("id");
        var fCat = new DataField<string>("cat", nullable: true);
        var fVal = new DataField<double>("val");
        var pqSchema = new ParquetSchema(fId, fCat, fVal);

        int[] pIds = Enumerable.Range(1000, 120).ToArray();
        string?[] pCats = Enumerable.Range(0, 120).Select(i => i % 5 == 0 ? null : $"cat_{i % 4}").ToArray();
        double[] pVals = Enumerable.Range(0, 120).Select(i => i * 1.5).ToArray();

        using var pqMs = new MemoryStream();
        var pqOpts = new global::Parquet.ParquetOptions
        {
            CompressionMethod = global::Parquet.CompressionMethod.Zstd,
        };
        pqOpts.ColumnEncodingHints[fId.Path.ToString()] = global::Parquet.EncodingHint.DeltaBinaryPacked;
        pqOpts.ColumnEncodingHints[fCat.Path.ToString()] = global::Parquet.EncodingHint.Dictionary;
        await using (var pqWriter = await global::Parquet.ParquetWriter.CreateAsync(pqSchema, pqMs, pqOpts))
        {
            using var rg = pqWriter.CreateRowGroup();
            await rg.WriteAsync<int>(fId, pIds);
            await rg.WriteAsync(fCat, pCats);
            await rg.WriteAsync<double>(fVal, pVals);
        }

        byte[] pqBytes = pqMs.ToArray();
        using (var verifyMs = new MemoryStream(pqBytes, writable: false))
        await using (var verifyReader = await global::Parquet.ParquetReader.CreateAsync(verifyMs))
        {
            var cols = verifyReader.Metadata!.RowGroups[0].Columns;
            Assert.All(cols, c => Assert.Equal(global::Parquet.Meta.CompressionCodec.ZSTD, c.MetaData!.Codec));
            Assert.Contains(global::Parquet.Meta.Encoding.DELTA_BINARY_PACKED, cols[0].MetaData!.Encodings);
            Assert.Contains(cols[1].MetaData!.Encodings, e =>
                e == global::Parquet.Meta.Encoding.RLE_DICTIONARY ||
                e == global::Parquet.Meta.Encoding.PLAIN_DICTIONARY);
        }

        var gBatch = GlacierParquetReader.ReadBytes(pqBytes);
        Assert.Equal(120, gBatch.RowCount);
        for (int i = 0; i < 120; i++)
        {
            Assert.Equal(pIds[i], gBatch.Column(0).GetInt32(i));
            Assert.Equal(pCats[i] == null, gBatch.Column(1).IsNull(i));
            if (pCats[i] != null) Assert.Equal(pCats[i], gBatch.Column(1).GetString(i));
            Assert.Equal(pVals[i], gBatch.Column(2).GetDouble(i), 6);
        }
    }

    [Theory]
    [InlineData(ArrowIpcCompressionCodec.None)]
    [InlineData(ArrowIpcCompressionCodec.Lz4Frame)]
    [InlineData(ArrowIpcCompressionCodec.Zstd)]
    public void CompactIpcV2_And_ApacheArrowIpc_StreamAndFile_Roundtrips(ArrowIpcCompressionCodec codec)
    {
        var batch = MakeFlatMixedBatch(250, nullable: true);
        var opts = new ArrowIpcOptions { Compression = codec, MinSpaceSavings = 0.05 };

        // 1. Compact Columnar IPC v2
        using var compactMs = new MemoryStream();
        using (var w = new GlacierArrowStreamWriter(compactMs, opts, leaveOpen: true))
        {
            w.WriteSchema(batch.Schema);
            w.WriteRecordBatch(batch);
            w.WriteEndOfStream();
        }
        compactMs.Position = 0;
        using (var r = new GlacierArrowStreamReader(compactMs))
        {
            var readSchema = r.ReadSchema();
            Assert.Equal(batch.Schema.FieldCount, readSchema.FieldCount);
            var readBatch = r.ReadNextRecordBatch();
            Assert.NotNull(readBatch);
            AssertBatchEqual(batch, readBatch!);
            Assert.Null(r.ReadNextRecordBatch());
        }

        // 2. Standard Apache Arrow FlatBuffers IPC Stream
        using var arrowStreamMs = new MemoryStream();
        ApacheArrowIpcWriter.WriteStream(arrowStreamMs, batch.Schema, [batch], opts);
        arrowStreamMs.Position = 0;
        var streamBatches = ApacheArrowIpcReader.Read(arrowStreamMs);
        Assert.Single(streamBatches);
        AssertBatchEqual(batch, streamBatches[0]);

        // 3. Standard Apache Arrow FlatBuffers IPC File (ARROW1)
        byte[] arrowFileBytes = ApacheArrowIpcWriter.WriteFileToBytes(batch.Schema, [batch], opts);
        var fileBatches = ApacheArrowIpcReader.ReadBytes(arrowFileBytes);
        Assert.Single(fileBatches);
        AssertBatchEqual(batch, fileBatches[0]);
    }

    [Fact]
    public async Task ApacheArrowNuGet_Interop_Bidirectional()
    {
        // A. Apache.Arrow 22.1.0 writes IPC Stream & ARROW1 File -> Glacier ApacheArrowIpcReader reads it
        var netSchema = new ArrowNetSchema.Builder()
            .Field(f => f.Name("id").DataType(Int32Type.Default).Nullable(false))
            .Field(f => f.Name("score").DataType(DoubleType.Default).Nullable(true))
            .Field(f => f.Name("city").DataType(StringType.Default).Nullable(true))
            .Build();

        var idBuilder = new ArrowNetInt32Array.Builder().AppendRange([10, 20, 30, 40]);
        var scoreBuilder = new ArrowNetDoubleArray.Builder().Append(1.5).AppendNull().Append(3.5).Append(4.5);
        var cityBuilder = new ArrowNetStringArray.Builder().Append("London").Append("Helsinki").AppendNull().Append("Zurich");

        var netBatch = new ArrowNetRecordBatch(netSchema, [idBuilder.Build(), scoreBuilder.Build(), cityBuilder.Build()], 4);

        using var netFileMs = new MemoryStream();
        using (var fw = new ArrowNetFileWriter(netFileMs, netSchema, leaveOpen: true))
        {
            await fw.WriteRecordBatchAsync(netBatch);
            await fw.WriteEndAsync();
        }

        var gBatches = ApacheArrowIpcReader.ReadBytes(netFileMs.ToArray());
        Assert.Single(gBatches);
        Assert.Equal(4, gBatches[0].RowCount);
        Assert.Equal(10, gBatches[0].Column(0).GetInt32(0));
        Assert.True(gBatches[0].Column(1).IsNull(1));
        Assert.Equal(3.5, gBatches[0].Column(1).GetDouble(2), 6);
        Assert.Equal("Helsinki", gBatches[0].Column(2).GetString(1));
        Assert.True(gBatches[0].Column(2).IsNull(2));

        // B. Glacier ApacheArrowIpcWriter writes ARROW1 File -> Apache.Arrow 22.1.0 reads it
        var gSchema = new GlacierArrowSchema([
            new GlacierArrowField("id", GlacierArrowType.Int32, isNullable: false),
            new GlacierArrowField("score", GlacierArrowType.Double, isNullable: true),
            new GlacierArrowField("city", GlacierArrowType.Utf8, isNullable: true)
        ]);
        var batch = MakeFlatMixedBatch(50, nullable: true);
        byte[] glacierArrowFile = ApacheArrowIpcWriter.WriteFileToBytes(batch.Schema, [batch]);

        using var readMs = new MemoryStream(glacierArrowFile, writable: false);
        using var netReader = new ArrowNetFileReader(readMs);
        var readNetBatch = await netReader.ReadNextRecordBatchAsync();
        Assert.NotNull(readNetBatch);
        Assert.Equal(50, readNetBatch!.Length);
        var netIds = (ArrowNetInt32Array)readNetBatch.Column(0);
        var netScores = (ArrowNetDoubleArray)readNetBatch.Column(3);
        var netLabels = (ArrowNetStringArray)readNetBatch.Column(4);

        for (int i = 0; i < 50; i++)
        {
            Assert.Equal(batch.Column(0).GetInt32(i), netIds.GetValue(i)!.Value);
            Assert.Equal(batch.Column(3).GetDouble(i), netScores.GetValue(i)!.Value, 6);
            if (batch.Column(4).IsNull(i)) Assert.True(netLabels.IsNull(i));
            else Assert.Equal(batch.Column(4).GetString(i), netLabels.GetString(i));
        }
    }

    [Fact]
    public void CompactIpcV1_WriteRecordBatch_ZeroHeapAllocations()
    {
        var batch = MakeFlatMixedBatch(128, nullable: false);
        using var ms = new MemoryStream(16384);
        using var w = new GlacierArrowStreamWriter(ms, leaveOpen: true);
        w.WriteSchema(batch.Schema);
        w.WriteRecordBatch(batch); // warmup

        long before = GC.GetAllocatedBytesForCurrentThread();
        w.WriteRecordBatch(batch);
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, after - before);
    }

    [Fact]
    public void FastLanesBitUnpacker_Avx2AllWidths32And64_MatchScalarOracle()
    {
        Span<uint> actual32 = stackalloc uint[16];
        Span<uint> expected32 = stackalloc uint[16];

        for (int w = 1; w <= 32; w++)
        {
            int req = (16 * w + 7) >> 3;
            byte[] packed = new byte[req + 64];
            new Random(9000 + w).NextBytes(packed);

            FastLanesBitUnpacker.Unpack16_Scalar(packed.AsSpan(0, req), expected32, w);
            if (Avx2.IsSupported)
            {
                FastLanesBitUnpacker.Unpack16_Vector256(packed.AsSpan(0, req), actual32, w, req);
                for (int i = 0; i < 16; i++) Assert.Equal(expected32[i], actual32[i]);
            }
        }

        Span<ulong> actual64 = stackalloc ulong[8];
        Span<ulong> expected64 = stackalloc ulong[8];

        for (int w = 1; w <= 64; w++)
        {
            int req = (8 * w + 7) >> 3;
            byte[] packed = new byte[req + 64];
            new Random(11000 + w).NextBytes(packed);

            FastLanesBitUnpacker.Unpack8_64_Scalar(packed.AsSpan(0, req), expected64, w);
            if (Avx2.IsSupported)
            {
                FastLanesBitUnpacker.Unpack8_64_Vector256(packed.AsSpan(0, req), actual64, w, req);
                for (int i = 0; i < 8; i++) Assert.Equal(expected64[i], actual64[i]);
            }
        }
    }

    [Fact]
    public void SourceHygiene_ZeroSystemReflectionAndZeroProhibitedNames()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        string srcDir = Path.Combine(repoRoot!, "src", "Glacier.Formats");
        foreach (string file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("System.Reflection", text, StringComparison.Ordinal);
            Assert.DoesNotContain("NotImplementedException", text, StringComparison.Ordinal);
            Assert.DoesNotContain(string.Concat("bleed", "ing-edge"), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(string.Concat("bleed", "-edge"), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(string.Concat("SO", "TA"), text, StringComparison.Ordinal);
        }
    }

    private static string? FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "Glacier.Formats.slnx"))) return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    private static GlacierArrowRecordBatch MakeOrderedRangeBatch(int startId, int count)
    {
        var idField = new GlacierArrowField("id", GlacierArrowType.Int32, isNullable: false);
        var tagField = new GlacierArrowField("tag", GlacierArrowType.Utf8, isNullable: false);
        var schema = new GlacierArrowSchema([idField, tagField]);

        int[] ids = new int[count];
        string[] tags = new string[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = startId + i;
            tags[i] = $"row_{startId + i}";
        }

        return new GlacierArrowRecordBatch(schema, count, [
            new GlacierArrowColumn(idField, count, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
            BuildUtf8Col(tagField, tags!)
        ]);
    }

    private static GlacierArrowColumn BuildUtf8Col(GlacierArrowField field, string?[] values)
    {
        int n = values.Length;
        byte[] nulls = new byte[(n + 7) >> 3];
        int nullCount = 0;
        int[] offsets = new int[n + 1];
        using var ms = new MemoryStream();
        for (int i = 0; i < n; i++)
        {
            offsets[i] = (int)ms.Position;
            if (values[i] is string s)
            {
                nulls[i >> 3] |= (byte)(1 << (i & 7));
                ms.Write(Encoding.UTF8.GetBytes(s));
            }
            else
            {
                nullCount++;
            }
        }
        offsets[n] = (int)ms.Position;
        return new GlacierArrowColumn(
            field, n, nullCount,
            nullCount > 0 ? nulls : ReadOnlyMemory<byte>.Empty,
            MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(),
            ms.ToArray());
    }
}
