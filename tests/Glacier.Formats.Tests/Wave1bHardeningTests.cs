namespace Glacier.Formats.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;
using Xunit;

public sealed class Wave1bHardeningTests
{
    [Fact]
    public void ParquetReader_ReadColumnIndex_RejectsOversizedAndOutOfRangeLength()
    {
        using var ms = new MemoryStream(new byte[64]);
        var chunkTooLarge = new ColumnChunk
        {
            ColumnIndexOffset = 0,
            ColumnIndexLength = 1_500_000_000
        };
        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadColumnIndex(ms, chunkTooLarge));

        var chunkPastEof = new ColumnChunk
        {
            ColumnIndexOffset = 32,
            ColumnIndexLength = 64
        };
        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadColumnIndex(ms, chunkPastEof));
    }

    [Fact]
    public void ParquetReader_ReadOffsetIndex_RejectsOversizedAndOutOfRangeLength()
    {
        using var ms = new MemoryStream(new byte[64]);
        var chunkTooLarge = new ColumnChunk
        {
            OffsetIndexOffset = 0,
            OffsetIndexLength = 1_500_000_000
        };
        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadOffsetIndex(ms, chunkTooLarge));

        var chunkPastEof = new ColumnChunk
        {
            OffsetIndexOffset = 10,
            OffsetIndexLength = 100
        };
        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadOffsetIndex(ms, chunkPastEof));
    }

    [Fact]
    public void ParquetReader_ReadBloomFilter_RejectsOffsetPastStreamLength()
    {
        using var ms = new MemoryStream(new byte[64]);
        var chunk = new ColumnChunk
        {
            MetaData = new ColumnMetaData
            {
                BloomFilterOffset = 4096
            }
        };
        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadBloomFilter(ms, chunk));
    }

    [Fact]
    public void ArrowFlatBuffers_RejectsMalformedVtableAndHugeVector()
    {
        // Root offset = 4, negative vtable soffset points outside buffer
        byte[] badVtable = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(badVtable.AsSpan(0, 4), 4);
        BinaryPrimitives.WriteInt32LittleEndian(badVtable.AsSpan(4, 4), 1000);
        Assert.Throws<InvalidDataException>(() => ArrowFlatBuffers.ParseFooter(badVtable));

        // Truncated root offset
        Assert.Throws<InvalidDataException>(() => ArrowFlatBuffers.ParseFooter([1, 2]));

        // Valid vtable pointing to a Schema whose fields vector length is 50_000_000 (exceeds MaxVectorLength)
        byte[] buf = new byte[32];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 12);          // root = 12
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), 8);          // vtable at 4: len=8 (2 slots)
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), 8);          // objLen=8
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 0);          // slot 0 absent
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), 4);         // slot 1 at tablePos+4 = 16
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), 8);          // soffset: 12 - 8 = 4
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 4);          // indirect: 16 + 4 = 20
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), 50_000_000); // vector count = 50M
        Assert.Throws<InvalidDataException>(() => ArrowFlatBuffers.ParseSchema(buf, 12));
    }

    [Fact]
    public void Dremel_SingleRowGroup_InterleavedNullAndEmptyLists_RoundTripsExact()
    {
        var idField = new ArrowField("id", ArrowType.Int32, isNullable: false);
        var elemField = new ArrowField("element", ArrowType.Int32, isNullable: true);
        var listField = ArrowField.List("nums", elemField, isNullable: true);
        var schema = new ArrowSchema([idField, listField]);

        // 6 rows in a SINGLE row group:
        // row 0: [100]
        // row 1: null
        // row 2: []
        // row 3: [200, 201]
        // row 4: null
        // row 5: [300]
        const int rows = 6;
        int[] ids = [0, 1, 2, 3, 4, 5];
        byte[] listNullBmp = [0b0010_1101]; // rows 1 and 4 are null
        int[] listOff = [0, 1, 1, 1, 3, 3, 4];
        int[] elems = [100, 200, 201, 300];

        var idCol = new ArrowColumn(idField, rows, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray());
        var elemCol = new ArrowColumn(elemField, elems.Length, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(elems.AsSpan()).ToArray());
        var listCol = new ArrowColumn(listField, rows, 2, listNullBmp, MemoryMarshal.AsBytes(listOff.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty, [elemCol]);

        var batch = new ArrowRecordBatch(schema, rows, [idCol, listCol]);
        byte[] parquet = ParquetWriter.WriteToBytes(batch, new ParquetWriteOptions { RowGroupSize = 100 });
        var restored = ParquetReader.ReadBytes(parquet);

        Assert.Equal(rows, restored.RowCount);
        var rList = restored.Column(1);
        var rElem = rList.Children[0];

        Assert.False(rList.IsNull(0));
        var (s0, c0) = rList.GetListRange(0);
        Assert.Equal(1, c0);
        Assert.Equal(100, rElem.GetInt32(s0));

        Assert.True(rList.IsNull(1));

        Assert.False(rList.IsNull(2));
        Assert.Equal(0, rList.GetListRange(2).Count);

        Assert.False(rList.IsNull(3));
        var (s3, c3) = rList.GetListRange(3);
        Assert.Equal(2, c3);
        Assert.Equal(200, rElem.GetInt32(s3));
        Assert.Equal(201, rElem.GetInt32(s3 + 1));

        Assert.True(rList.IsNull(4));

        Assert.False(rList.IsNull(5));
        var (s5, c5) = rList.GetListRange(5);
        Assert.Equal(1, c5);
        Assert.Equal(300, rElem.GetInt32(s5));
    }

    [Fact]
    public void ParquetPredicate_NaN_AndNegativeZero_AndUnsignedOrdering()
    {
        // NaN stats must never prune
        byte[] nanBytes = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(nanBytes, double.NaN);
        var nanStats = new ParquetStatistics { MinValue = nanBytes, MaxValue = nanBytes };
        var predEq = ParquetPredicate.Eq("x", ParquetValue.FromDouble(1.0));
        Assert.True(predEq.MayMatchStats(_ => (ParquetType.Double, false, nanStats, null)));

        // NaN query literal must never prune finite stats
        byte[] zeroBytes = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(zeroBytes, 0.0);
        var zeroStats = new ParquetStatistics { MinValue = zeroBytes, MaxValue = zeroBytes };
        var predNan = ParquetPredicate.Eq("x", ParquetValue.FromDouble(double.NaN));
        Assert.True(predNan.MayMatchStats(_ => (ParquetType.Double, false, zeroStats, null)));

        // Total ordering: -0.0 < +0.0
        Assert.True(ParquetValue.FromDouble(-0.0).CompareTo(ParquetValue.FromDouble(+0.0)) < 0);
        Assert.True(ParquetValue.FromFloat(-0.0f).CompareTo(ParquetValue.FromFloat(+0.0f)) < 0);

        // UInt32 high-bit ordering: [0x0000_0001 .. 0xFFFF_FFFF] must match 0x8000_0000
        byte[] minU32 = new byte[4];
        byte[] maxU32 = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(minU32, 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(maxU32, uint.MaxValue);
        var u32Stats = new ParquetStatistics { MinValue = minU32, MaxValue = maxU32 };
        var predU32 = ParquetPredicate.Eq("u", ParquetValue.FromInt64(0x8000_0000L));
        Assert.True(predU32.MayMatchStats(_ => (ParquetType.Int32, true, u32Stats, null)));

        // UInt64 high-bit ordering: [1 .. ulong.MaxValue] must match unchecked((long)0x8000_0000_0000_0000UL) and FromInt32(5)
        byte[] minU64 = new byte[8];
        byte[] maxU64 = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(minU64, 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(maxU64, ulong.MaxValue);
        var u64Stats = new ParquetStatistics { MinValue = minU64, MaxValue = maxU64 };
        var predU64 = ParquetPredicate.Eq("u64", ParquetValue.FromInt64(unchecked((long)0x8000_0000_0000_0000UL)));
        Assert.True(predU64.MayMatchStats(_ => (ParquetType.Int64, true, u64Stats, null)));
        var predU64FromI32 = ParquetPredicate.Eq("u64", ParquetValue.FromInt32(5));
        Assert.True(predU64FromI32.MayMatchStats(_ => (ParquetType.Int64, true, u64Stats, null)));
        var predU64NegI32 = ParquetPredicate.Eq("u64", ParquetValue.FromInt32(-1));
        Assert.False(predU64NegI32.MayMatchStats(_ => (ParquetType.Int64, true, u64Stats, null)));

        // Bloom filter with -0.0 vs +0.0 must not falsely prune
        var zeroBloom = new ParquetBloomFilter(128);
        zeroBloom.InsertDouble(-0.0);
        var predPosZero = ParquetPredicate.Eq("d", ParquetValue.FromDouble(+0.0));
        Assert.True(predPosZero.MayMatchStats(_ => (ParquetType.Double, false, null, zeroBloom)));

        // Bloom filter width mismatch: Int32 literal against Int64 column must widen cleanly and match
        var bloom = new ParquetBloomFilter(128);
        bloom.InsertInt64(42L);
        var predI32 = ParquetPredicate.Eq("id", ParquetValue.FromInt32(42));
        Assert.True(predI32.MayMatchStats(_ => (ParquetType.Int64, false, null, bloom)));
    }
}
