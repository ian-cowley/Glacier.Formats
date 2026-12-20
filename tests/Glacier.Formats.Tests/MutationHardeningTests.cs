namespace Glacier.Formats.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;
using Xunit;

public sealed class MutationHardeningTests
{
    // -------------------------------------------------------------------------
    // ArrowIpcParser
    // -------------------------------------------------------------------------

    [Fact]
    public void ArrowIpcParser_PrefixAndHeader_Boundaries()
    {
        Assert.False(ArrowIpcParser.TryReadPrefix(new byte[7], out _));

        // Direct non-continuation marker at int.MaxValue vs int.MaxValue + 1.
        byte[] prefixBuf = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(prefixBuf, (uint)int.MaxValue);
        Assert.True(ArrowIpcParser.TryReadPrefix(prefixBuf, out int len));
        Assert.Equal(int.MaxValue, len);

        BinaryPrimitives.WriteUInt32LittleEndian(prefixBuf, (uint)int.MaxValue + 1u);
        Assert.False(ArrowIpcParser.TryReadPrefix(prefixBuf, out _));

        // Continuation marker with negative length.
        BinaryPrimitives.WriteUInt32LittleEndian(prefixBuf, ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(prefixBuf.AsSpan(4), -1);
        Assert.False(ArrowIpcParser.TryReadPrefix(prefixBuf, out _));

        // Metadata length 0 => EOS.
        BinaryPrimitives.WriteInt32LittleEndian(prefixBuf.AsSpan(4), 0);
        Assert.True(ArrowIpcParser.TryReadMessageHeader(prefixBuf, out int mLen, out ArrowMessageType mType, out long bLen, out int consumed));
        Assert.Equal(0, mLen);
        Assert.Equal(ArrowMessageType.None, mType);
        Assert.Equal(0, bLen);
        Assert.Equal(8, consumed);

        // Metadata length 15 (< 16) rejected; length 16 valid.
        byte[] msg = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(msg, ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(4), 15);
        Assert.False(ArrowIpcParser.TryReadMessageHeader(msg, out _, out _, out _, out _));

        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(4), 16);
        msg[8] = (byte)ArrowMessageType.None;
        Assert.False(ArrowIpcParser.TryReadMessageHeader(msg, out _, out _, out _, out _));

        msg[8] = 250; // undefined enum
        Assert.False(ArrowIpcParser.TryReadMessageHeader(msg, out _, out _, out _, out _));

        msg[8] = (byte)ArrowMessageType.Schema;
        BinaryPrimitives.WriteInt64LittleEndian(msg.AsSpan(12), -1L);
        Assert.False(ArrowIpcParser.TryReadMessageHeader(msg, out _, out _, out _, out _));

        BinaryPrimitives.WriteInt64LittleEndian(msg.AsSpan(12), 0L);
        Assert.True(ArrowIpcParser.TryReadMessageHeader(msg, out mLen, out mType, out bLen, out consumed));
        Assert.Equal(16, mLen);
        Assert.Equal(ArrowMessageType.Schema, mType);
        Assert.Equal(0L, bLen);
        Assert.Equal(24, consumed);

        // Metadata length exceeding buffer rejected; exceeding MaxMetadataLength rejected.
        Assert.False(ArrowIpcParser.TryReadMessageHeader(msg.AsSpan(0, 23), out _, out _, out _, out _));
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(4), ArrowIpcParser.MaxMetadataLength + 1);
        Assert.False(ArrowIpcParser.TryReadMessageHeader(msg, out _, out _, out _, out _));
    }

    // -------------------------------------------------------------------------
    // ParquetRleCodec
    // -------------------------------------------------------------------------

    [Fact]
    public void ParquetRleCodec_GetMaxEncodedLength_Boundaries()
    {
        Assert.Contains("negative", Assert.Throws<ArgumentOutOfRangeException>(() => ParquetRleCodec.GetMaxEncodedLength(-1, 4)).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0 and 32", Assert.Throws<ArgumentOutOfRangeException>(() => ParquetRleCodec.GetMaxEncodedLength(4, -1)).Message, StringComparison.Ordinal);
        Assert.Contains("0 and 32", Assert.Throws<ArgumentOutOfRangeException>(() => ParquetRleCodec.GetMaxEncodedLength(4, 33)).Message, StringComparison.Ordinal);
        Assert.Equal(0, ParquetRleCodec.GetMaxEncodedLength(0, 4));
        Assert.Equal(5, ParquetRleCodec.GetMaxEncodedLength(10, 0));
        Assert.Equal(5 + 2 * (1 + 32), ParquetRleCodec.GetMaxEncodedLength(9, 32));
        Assert.Equal(5 + 1 * (1 + 32), ParquetRleCodec.GetMaxEncodedLength(8, 32));
    }

    [Fact]
    public void ParquetRleCodec_EncodeDecode_EdgesAndErrors()
    {
        uint[] scratchOut = new uint[4];
        byte[] enc = new byte[128];

        Assert.Contains("0 and 32", Assert.Throws<ArgumentOutOfRangeException>(() => ParquetRleCodec.Decode([], -1, scratchOut)).Message, StringComparison.Ordinal);
        Assert.Contains("0 and 32", Assert.Throws<ArgumentOutOfRangeException>(() => ParquetRleCodec.Decode([], 33, scratchOut)).Message, StringComparison.Ordinal);
        Assert.Contains("0 and 32", Assert.Throws<ArgumentOutOfRangeException>(() => ParquetRleCodec.Encode([1u], -1, enc)).Message, StringComparison.Ordinal);
        Assert.Contains("0 and 32", Assert.Throws<ArgumentOutOfRangeException>(() => ParquetRleCodec.Encode([1u], 33, enc)).Message, StringComparison.Ordinal);

        // BitWidth 0 encode/decode.
        Assert.Equal(0, ParquetRleCodec.Encode([], 4, enc));
        int w0 = ParquetRleCodec.Encode([0u, 0u, 0u, 0u], 0, enc);
        Assert.Equal(1, w0);
        scratchOut.AsSpan().Fill(99u);
        Assert.Equal(4, ParquetRleCodec.Decode(enc.AsSpan(0, w0), 0, scratchOut));
        Assert.Equal([0u, 0u, 0u, 0u], scratchOut);

        // Exact runLen == 8 emits compact RLE header (8 << 1 == 0x10) into exact-sized buffer (2 bytes).
        uint[] run8 = [7u, 7u, 7u, 7u, 7u, 7u, 7u, 7u];
        byte[] exactRleBuf = new byte[2];
        int w8 = ParquetRleCodec.Encode(run8, 8, exactRleBuf);
        Assert.Equal(2, w8);
        Assert.Equal(0x10, exactRleBuf[0]);
        Assert.Equal(7, exactRleBuf[1]);

        // Exact-sized bit-packed destination buffer (1 header + 8 bytes for 8 values at 8 bits).
        uint[] bpExact = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u];
        byte[] exactBpBuf = new byte[9];
        int wExactBp = ParquetRleCodec.Encode(bpExact, 8, exactBpBuf);
        Assert.Equal(9, wExactBp);
        uint[] dExactBp = new uint[8];
        Assert.Equal(8, ParquetRleCodec.Decode(exactBpBuf, 8, dExactBp));
        Assert.Equal(bpExact, dExactBp);

        // 16 values: first 8 non-uniform, last 8 uniform (exact total - checkIdx == 8) splits into BP + RLE.
        uint[] bpThenRun8 = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, 9u, 9u, 9u, 9u, 9u, 9u, 9u];
        int wSplit = ParquetRleCodec.Encode(bpThenRun8, 8, enc);
        Assert.Equal(9 + 2, wSplit);
        uint[] dSplit = new uint[16];
        Assert.Equal(16, ParquetRleCodec.Decode(enc.AsSpan(0, wSplit), 8, dSplit));
        Assert.Equal(bpThenRun8, dSplit);

        // 16 values: first 8 non-uniform, last 8 differ ONLY at index 15 (k == 7) => stays 1 BP run.
        uint[] bpThenAlmostRun8 = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, 9u, 9u, 9u, 9u, 9u, 9u, 10u];
        int wNoSplit = ParquetRleCodec.Encode(bpThenAlmostRun8, 8, enc);
        Assert.Equal(1 + 16, wNoSplit);
        uint[] dNoSplit = new uint[16];
        Assert.Equal(16, ParquetRleCodec.Decode(enc.AsSpan(0, wNoSplit), 8, dNoSplit));
        Assert.Equal(bpThenAlmostRun8, dNoSplit);

        // Exact runLen == 7 emits bit-packed header ((1 << 1) | 1 == 0x03).
        uint[] run7 = [0xDEADBEEFu, 0xDEADBEEFu, 0xDEADBEEFu, 0xDEADBEEFu, 0xDEADBEEFu, 0xDEADBEEFu, 0xDEADBEEFu, 0x12345678u];
        int w7 = ParquetRleCodec.Encode(run7, 32, enc);
        Assert.Equal(0x03, enc[0]);
        uint[] d7 = new uint[8];
        Assert.Equal(8, ParquetRleCodec.Decode(enc.AsSpan(0, w7), 32, d7));
        Assert.Equal(run7, d7);

        // Multi-group bit-pack with 13-bit values and trailing group zero-padding clear.
        uint[] bp13 = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u];
        byte[] enc13 = new byte[128];
        enc13.AsSpan().Fill(0xFF);
        int w13 = ParquetRleCodec.Encode(bp13, 13, enc13);
        Assert.Equal(0, enc13[w13 - 1]); // padding cleared at end of last 8-value group
        uint[] d13 = new uint[bp13.Length];
        Assert.Equal(bp13.Length, ParquetRleCodec.Decode(enc13.AsSpan(0, w13), 13, d13));
        Assert.Equal(bp13, d13);

        // Decode stops when destOffset == totalDest even with trailing bytes remaining.
        uint[] exact2 = new uint[2];
        Assert.Equal(2, ParquetRleCodec.Decode([0x04, 0x2A, 0x04, 0x7F], 8, exact2));
        Assert.Equal([0x2Au, 0x2Au], exact2);

        // Mixed bit-pack followed by group-aligned uniform run of 8 (breaks bit-pack) + tail of 3.
        uint[] mixed = new uint[19];
        for (int i = 0; i < 8; i++) mixed[i] = (uint)(i + 1);
        for (int i = 8; i < 16; i++) mixed[i] = 0x55u;
        mixed[16] = 1u;
        mixed[17] = 2u;
        mixed[18] = 3u;
        byte[] encMixed = new byte[256];
        int wm = ParquetRleCodec.Encode(mixed, 9, encMixed);
        uint[] dm = new uint[mixed.Length];
        Assert.Equal(mixed.Length, ParquetRleCodec.Decode(encMixed.AsSpan(0, wm), 9, dm));
        Assert.Equal(mixed, dm);

        // High-bit masking on encode for bitWidth < 32.
        uint[] masked = [0xFFu, 0xFFu, 0xFFu, 0xFFu, 0xFFu, 0xFFu, 0xFFu, 0xFFu];
        int wMask = ParquetRleCodec.Encode(masked, 3, enc);
        Assert.Equal(2, wMask);
        uint[] dMask = new uint[8];
        ParquetRleCodec.Decode(enc.AsSpan(0, wMask), 3, dMask);
        Assert.All(dMask, v => Assert.Equal(7u, v));

        // Short destination buffers on encode (RLE, bit-pack, varint).
        Assert.Contains("too small", Assert.Throws<ArgumentException>(() => ParquetRleCodec.Encode(masked, 16, new byte[2])).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("too small", Assert.Throws<ArgumentException>(() => ParquetRleCodec.Encode([1u, 2u, 3u, 4u], 8, new byte[3])).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("too small", Assert.Throws<ArgumentException>(() => ParquetRleCodec.Encode(new uint[200], 8, new byte[1])).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("too small", Assert.Throws<ArgumentException>(() => ParquetRleCodec.Encode(new uint[2], 8, [])).Message, StringComparison.OrdinalIgnoreCase);

        // Decode error paths: truncated varint, >5-byte varint, overflow varint, zero-group bp, truncated RLE/bp.
        Assert.Contains("Truncated", Assert.Throws<InvalidDataException>(() => ParquetRleCodec.Decode([0x80], 4, scratchOut)).Message, StringComparison.Ordinal);
        Assert.Contains("overflows UInt32", Assert.Throws<InvalidDataException>(() => ParquetRleCodec.Decode([0x80, 0x80, 0x80, 0x80, 0x10], 4, scratchOut)).Message, StringComparison.Ordinal);
        Assert.Contains("overflows UInt32", Assert.Throws<InvalidDataException>(() => ParquetRleCodec.Decode([0x80, 0x80, 0x80, 0x80, 0x80, 0x00], 4, scratchOut)).Message, StringComparison.Ordinal);
        Assert.Contains("zero-group", Assert.Throws<InvalidDataException>(() => ParquetRleCodec.Decode([0x01], 4, scratchOut)).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Truncated Parquet RLE run", Assert.Throws<InvalidDataException>(() => ParquetRleCodec.Decode([0x04, 0x01], 16, scratchOut)).Message, StringComparison.Ordinal);
        Assert.Contains("Truncated Parquet RLE bit-packed", Assert.Throws<InvalidDataException>(() => ParquetRleCodec.Decode([0x03, 0x01], 8, scratchOut)).Message, StringComparison.Ordinal);
        Assert.Contains("overflows Int32", Assert.Throws<InvalidDataException>(() => ParquetRleCodec.Decode([0xFF, 0xFF, 0xFF, 0xFF, 0x01], 32, scratchOut)).Message, StringComparison.Ordinal);

        // Valid multi-byte RLE header + countU > int.MaxValue clamped to dest length.
        byte[] hugeRle = [0xFE, 0xFF, 0xFF, 0xFF, 0x0F, 0x2A];
        uint[] smallDst = new uint[3];
        Assert.Equal(3, ParquetRleCodec.Decode(hugeRle, 8, smallDst));
        Assert.Equal([0x2Au, 0x2Au, 0x2Au], smallDst);
    }

    // -------------------------------------------------------------------------
    // ParquetBloomFilter
    // -------------------------------------------------------------------------

    [Fact]
    public void ParquetBloomFilter_SizingInsertLookupAndSerialization()
    {
        Assert.Contains("between 0 and", Assert.Throws<ArgumentOutOfRangeException>(() => new ParquetBloomFilter(-1)).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("between 0 and", Assert.Throws<ArgumentOutOfRangeException>(() => new ParquetBloomFilter(128 * 1024 * 1024 + 1)).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(32, new ParquetBloomFilter(0).NumBytes);
        Assert.Equal(64, new ParquetBloomFilter(33).NumBytes);
        Assert.Equal(128 * 1024 * 1024, new ParquetBloomFilter(128 * 1024 * 1024).NumBytes);

        Assert.Equal(32, ParquetBloomFilter.OptimalNumBytes(0));
        Assert.Equal(32, ParquetBloomFilter.OptimalNumBytes(-5));
        Assert.Throws<ArgumentOutOfRangeException>(() => ParquetBloomFilter.OptimalNumBytes(100, 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ParquetBloomFilter.OptimalNumBytes(100, 1.0));
        Assert.Equal(2048, ParquetBloomFilter.OptimalNumBytes(1000, 0.01));

        var bf = new ParquetBloomFilter(128);
        bf.Insert("alpha"u8);
        bf.InsertInt32(42);
        bf.InsertInt64(9001L);
        bf.InsertFloat(3.5f);
        bf.InsertDouble(-2.25);

        Assert.True(bf.MightContain("alpha"u8));
        Assert.True(bf.MightContainInt32(42));
        Assert.True(bf.MightContainInt64(9001L));
        Assert.True(bf.MightContainFloat(3.5f));
        Assert.True(bf.MightContainDouble(-2.25));
        Assert.False(bf.MightContainInt32(-987654321));

        Assert.Contains("at least 128", Assert.Throws<ArgumentException>(() => bf.WriteBitset(new byte[bf.NumBytes - 1])).Message, StringComparison.OrdinalIgnoreCase);
        byte[] raw = new byte[bf.NumBytes];
        bf.WriteBitset(raw);

        Assert.Contains("multiple of 32", Assert.Throws<InvalidDataException>(() => ParquetBloomFilter.FromBitset(new byte[16])).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("multiple of 32", Assert.Throws<InvalidDataException>(() => ParquetBloomFilter.FromBitset(new byte[33])).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(32, ParquetBloomFilter.FromBitset(new byte[32]).NumBytes);
        var roundTripped = ParquetBloomFilter.FromBitset(raw);
        Assert.Equal(bf.NumBytes, roundTripped.NumBytes);
        Assert.True(roundTripped.MightContain("alpha"u8));
        Assert.True(roundTripped.MightContainInt32(42));
        Assert.True(roundTripped.MightContainDouble(-2.25));
    }

    // -------------------------------------------------------------------------
    // DremelCodec
    // -------------------------------------------------------------------------

    [Fact]
    public void DremelCodec_ShredAndMaterialize_NullableBooleansStringsStructsAndListsAcrossByteBoundary()
    {
        // Build 10-row schema covering Bool, Utf8, Int32, Struct{s,b}, and List<Utf8>.
        var boolField = new ArrowField("b", ArrowType.Boolean, isNullable: true);
        var strField = new ArrowField("s", ArrowType.Utf8, isNullable: true);
        var intField = new ArrowField("i", ArrowType.Int32, isNullable: true);
        var structField = new ArrowField("st", ArrowType.Struct, isNullable: true, [strField, boolField]);
        var listItem = new ArrowField("item", ArrowType.Utf8, isNullable: true);
        var listField = new ArrowField("li", ArrowType.List, isNullable: true, [listItem]);
        var schema = new ArrowSchema([boolField, strField, intField, structField, listField]);
        var tree = ParquetSchemaTree.FromArrowSchema(schema);

        const int rows = 10;
        byte[] boolNulls = [0b1111_0101, 0b0000_0010]; // rows 1,3,8,null
        byte[] boolData = [0b1010_0100, 0b0000_0010];
        var boolCol = new ArrowColumn(boolField, rows, 3, boolNulls, ReadOnlyMemory<byte>.Empty, boolData);

        // Strings: mix empty, non-empty, and null.
        byte[] strNulls = [0b0000_0000, 0b0000_0000]; // all null => triggers empty non-null UTF8 branch
        int[] strOffsets = new int[rows + 1];
        var strCol = new ArrowColumn(strField, rows, rows, strNulls, MemoryMarshal.AsBytes(strOffsets.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty);

        // Int32: rows 0..9 with nulls at 2 and 9.
        byte[] intNulls = [0b1111_1011, 0b0000_0001];
        byte[] intData = new byte[rows * 4];
        for (int r = 0; r < rows; r++) BinaryPrimitives.WriteInt32LittleEndian(intData.AsSpan(r * 4), r * 10);
        var intCol = new ArrowColumn(intField, rows, 2, intNulls, ReadOnlyMemory<byte>.Empty, intData);

        // Struct with 2 nulls (rows 0, 9), child UTF8 has non-empty strings.
        byte[] stNulls = [0b1111_1110, 0b0000_0001];
        var stOffsets = new int[rows + 1];
        using var stBytesMs = new MemoryStream();
        for (int r = 0; r < rows; r++)
        {
            stOffsets[r] = (int)stBytesMs.Position;
            if (r % 2 == 0)
            {
                byte[] b = Encoding.UTF8.GetBytes($"r{r}");
                stBytesMs.Write(b);
            }
        }
        stOffsets[rows] = (int)stBytesMs.Position;
        var stStrChild = new ArrowColumn(strField, rows, 0, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(stOffsets.AsSpan()).ToArray(), stBytesMs.ToArray());
        var stBoolChild = new ArrowColumn(boolField, rows, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, boolData);
        var structCol = new ArrowColumn(structField, rows, 2, stNulls, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, [stStrChild, stBoolChild]);

        // List<Utf8>: row 0 null, rows 1..9 all empty => exercises empty child list materialization branch.
        byte[] liNulls = [0b1111_1110, 0b0000_0011];
        int[] liOffsets = new int[rows + 1];
        var emptyItemCol = new ArrowColumn(listItem, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty);
        var listCol = new ArrowColumn(listField, rows, 1, liNulls, MemoryMarshal.AsBytes(liOffsets.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty, [emptyItemCol]);

        var batch = new ArrowRecordBatch(schema, rows, [boolCol, strCol, intCol, structCol, listCol]);
        var shredded = DremelCodec.ShredBatch(tree, batch);

        // Convert shredded leaf streams back into DecodedLeafStream objects and materialize.
        var decoded = new DecodedLeafStream[shredded.Length];
        for (int i = 0; i < shredded.Length; i++)
        {
            var ls = shredded[i];
            var nn = ls.NonNullLeafValues;
            int total = ls.RepLevels.Count;
            uint maxDef = (uint)ls.Leaf.MaxDefLevel;

            byte[]? fixedOut = null;
            int[]? byteOffsetsOut = null;
            byte[]? byteDataOut = null;

            if (ls.Leaf.ArrowField.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
            {
                byteOffsetsOut = new int[total + 1];
                using var ms = new MemoryStream();
                int vIdx = 0;
                for (int e = 0; e < total; e++)
                {
                    byteOffsetsOut[e] = (int)ms.Position;
                    if (ls.DefLevels[e] == maxDef)
                    {
                        var sp = nn.GetBytes(vIdx++);
                        ms.Write(sp);
                    }
                }
                byteOffsetsOut[total] = (int)ms.Position;
                byteDataOut = ms.ToArray();
            }
            else if (ls.Leaf.ArrowField.DataType.Id == ArrowTypeId.Boolean)
            {
                fixedOut = new byte[(total + 7) >> 3];
                int vIdx = 0;
                for (int e = 0; e < total; e++)
                {
                    if (ls.DefLevels[e] == maxDef && nn.GetBoolean(vIdx++))
                    {
                        fixedOut[e >> 3] |= (byte)(1 << (e & 7));
                    }
                }
            }
            else
            {
                int w = ls.Leaf.ArrowField.EffectiveByteWidth;
                fixedOut = new byte[total * w];
                int vIdx = 0;
                for (int e = 0; e < total; e++)
                {
                    if (ls.DefLevels[e] == maxDef)
                    {
                        nn.DataBuffer.Span.Slice(vIdx * w, w).CopyTo(fixedOut.AsSpan(e * w, w));
                        vIdx++;
                    }
                }
            }

            decoded[i] = new DecodedLeafStream(ls.Leaf, ls.RepLevels.ToArray(), ls.DefLevels.ToArray(), total, fixedOut, byteOffsetsOut, byteDataOut);
        }

        ArrowColumn matBool = DremelCodec.MaterializeNode(tree.TopLevelNodes[0], decoded, rows);
        Assert.Equal(rows, matBool.Length);
        Assert.Equal(3, matBool.NullCount);
        Assert.True(matBool.IsNull(1));
        Assert.False(matBool.IsNull(2));
        Assert.True(matBool.GetBoolean(2));
        Assert.False(matBool.GetBoolean(4));
        Assert.True(matBool.GetBoolean(9));

        ArrowColumn matStr = DremelCodec.MaterializeNode(tree.TopLevelNodes[1], decoded, rows);
        Assert.Equal(rows, matStr.NullCount);

        ArrowColumn matInt = DremelCodec.MaterializeNode(tree.TopLevelNodes[2], decoded, rows);
        Assert.Equal(2, matInt.NullCount);
        Assert.False(matInt.IsNull(0));
        Assert.False(matInt.IsNull(1));
        Assert.True(matInt.IsNull(2));
        Assert.False(matInt.IsNull(3));
        Assert.False(matInt.IsNull(7));
        Assert.False(matInt.IsNull(8));
        Assert.True(matInt.IsNull(9));
        Assert.Equal(30, matInt.GetInt32(3));
        Assert.Equal(80, matInt.GetInt32(8));

        ArrowColumn matStruct = DremelCodec.MaterializeNode(tree.TopLevelNodes[3], decoded, rows);
        Assert.Equal(2, matStruct.NullCount);
        Assert.True(matStruct.IsNull(0));
        Assert.False(matStruct.IsNull(1));
        Assert.False(matStruct.IsNull(8));
        Assert.True(matStruct.IsNull(9));
        Assert.False(matStruct.IsNull(2));

        ArrowColumn matList = DremelCodec.MaterializeNode(tree.TopLevelNodes[4], decoded, rows);
        Assert.Equal(1, matList.NullCount);
        Assert.True(matList.IsNull(0));
        Assert.Equal((0, 0), matList.GetListRange(1));
        Assert.Equal(0, matList.Children[0].Length);
    }

    [Fact]
    public void DremelCodec_NestedEmptyStructListAndZeroNulls_PreserveEmptyBitmapsAndSpans()
    {
        // Schema: List<Struct{x: Int32, y: Utf8}>, List<List<Int32>>, non-null Int32/Bool/Utf8.
        var xField = new ArrowField("x", ArrowType.Int32, isNullable: false);
        var yField = new ArrowField("y", ArrowType.Utf8, isNullable: false);
        var innerStruct = new ArrowField("item", ArrowType.Struct, isNullable: false, [xField, yField]);
        var listOfStruct = new ArrowField("ls", ArrowType.List, isNullable: false, [innerStruct]);

        var innerInt = new ArrowField("item", ArrowType.Int32, isNullable: false);
        var innerList = new ArrowField("item", ArrowType.List, isNullable: false, [innerInt]);
        var listOfList = new ArrowField("ll", ArrowType.List, isNullable: false, [innerList]);

        var reqInt = new ArrowField("ri", ArrowType.Int32, isNullable: false);
        var schema = new ArrowSchema([listOfStruct, listOfList, reqInt]);
        var tree = ParquetSchemaTree.FromArrowSchema(schema);

        // Empty List<Struct> (row 0 = []) and empty List<List<Int32>> (row 0 = []).
        var emptyX = new ArrowColumn(xField, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
        var emptyY = new ArrowColumn(yField, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty);
        var emptyStruct = new ArrowColumn(innerStruct, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, [emptyX, emptyY]);
        var lsCol = new ArrowColumn(listOfStruct, 1, 0, ReadOnlyMemory<byte>.Empty, new byte[8], ReadOnlyMemory<byte>.Empty, [emptyStruct]);

        var emptyInnerInt = new ArrowColumn(innerInt, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
        var emptyInnerList = new ArrowColumn(innerList, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty, [emptyInnerInt]);
        var llCol = new ArrowColumn(listOfList, 1, 0, ReadOnlyMemory<byte>.Empty, new byte[8], ReadOnlyMemory<byte>.Empty, [emptyInnerList]);

        byte[] reqIntData = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(reqIntData, 77);
        var riCol = new ArrowColumn(reqInt, 1, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, reqIntData);

        var batch = new ArrowRecordBatch(schema, 1, [lsCol, llCol, riCol]);
        var shredded = DremelCodec.ShredBatch(tree, batch);
        var decoded = new DecodedLeafStream[shredded.Length];
        for (int i = 0; i < shredded.Length; i++)
        {
            var ls = shredded[i];
            int total = ls.RepLevels.Count;
            decoded[i] = new DecodedLeafStream(ls.Leaf, [.. ls.RepLevels], [.. ls.DefLevels], total, reqIntData, new int[total + 1], []);
        }

        ArrowColumn mLs = DremelCodec.MaterializeNode(tree.TopLevelNodes[0], decoded, 1);
        Assert.Equal(0, mLs.NullCount);
        Assert.True(mLs.NullBitmap.IsEmpty);
        Assert.Equal(0, mLs.Children[0].Length);
        Assert.Equal(2, mLs.Children[0].Children.Count);

        ArrowColumn mLl = DremelCodec.MaterializeNode(tree.TopLevelNodes[1], decoded, 1);
        Assert.Equal(0, mLl.NullCount);
        Assert.True(mLl.NullBitmap.IsEmpty);
        Assert.Equal(0, mLl.Children[0].Length);

        ArrowColumn mRi = DremelCodec.MaterializeNode(tree.TopLevelNodes[2], decoded, 1);
        Assert.Equal(0, mRi.NullCount);
        Assert.True(mRi.NullBitmap.IsEmpty);
        Assert.Equal(77, mRi.GetInt32(0));

        // Direct non-null List<Struct> with multiple rows & elements covers CountBoundariesBefore + ResolveChildSpanByOrdinal.
        var nonNullLeafX = new ArrowField("x", ArrowType.Int32, isNullable: false);
        var nonNullLeafY = new ArrowField("y", ArrowType.Utf8, isNullable: false);
        var nonNullSt = new ArrowField("item", ArrowType.Struct, isNullable: false, [nonNullLeafX, nonNullLeafY]);
        var nonNullLs = new ArrowField("ls", ArrowType.List, isNullable: false, [nonNullSt]);
        var t2 = ParquetSchemaTree.FromArrowSchema(new ArrowSchema([nonNullLs]));

        byte[] xBuf = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(xBuf.AsSpan(0), 10);
        BinaryPrimitives.WriteInt32LittleEndian(xBuf.AsSpan(4), 20);
        BinaryPrimitives.WriteInt32LittleEndian(xBuf.AsSpan(8), 30);
        var xCol2 = new ArrowColumn(nonNullLeafX, 3, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, xBuf);

        byte[] yBytes = Encoding.UTF8.GetBytes("abcde");
        int[] yOff = [0, 1, 3, 5]; // "a", "bc", "de"
        var yCol2 = new ArrowColumn(nonNullLeafY, 3, 0, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(yOff.AsSpan()).ToArray(), yBytes);

        var stCol2 = new ArrowColumn(nonNullSt, 3, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, [xCol2, yCol2]);
        int[] lsOff2 = [0, 2, 3]; // row 0 = [elem0, elem1], row 1 = [elem2]
        var lsCol2 = new ArrowColumn(nonNullLs, 2, 0, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(lsOff2.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty, [stCol2]);

        var sh2 = DremelCodec.ShredBatch(t2, new ArrowRecordBatch(new ArrowSchema([nonNullLs]), 2, [lsCol2]));
        var dec2 = new DecodedLeafStream[2];
        dec2[0] = new DecodedLeafStream(sh2[0].Leaf, [.. sh2[0].RepLevels], [.. sh2[0].DefLevels], 3, xBuf, null, null);
        dec2[1] = new DecodedLeafStream(sh2[1].Leaf, [.. sh2[1].RepLevels], [.. sh2[1].DefLevels], 3, null, yOff, yBytes);

        ArrowColumn m2 = DremelCodec.MaterializeNode(t2.TopLevelNodes[0], dec2, 2);
        Assert.Equal(2, m2.Length);
        Assert.Equal(0, m2.NullCount);
        Assert.True(m2.NullBitmap.IsEmpty);
        Assert.Equal((0, 2), m2.GetListRange(0));
        Assert.Equal((2, 1), m2.GetListRange(1));
        Assert.Equal(10, m2.Children[0].Children[0].GetInt32(0));
        Assert.Equal(30, m2.Children[0].Children[0].GetInt32(2));
        Assert.Equal("bc", Encoding.UTF8.GetString(m2.Children[0].Children[1].GetBytes(1)));
        Assert.Equal("de", Encoding.UTF8.GetString(m2.Children[0].Children[1].GetBytes(2)));
    }
}
