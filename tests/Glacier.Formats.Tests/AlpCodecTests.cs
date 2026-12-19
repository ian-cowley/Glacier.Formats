namespace Glacier.Formats.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Glacier.Formats.Encoding;
using Xunit;

public sealed class AlpCodecTests
{
    private static void AssertDoublesBitEqual(ReadOnlySpan<double> expected, ReadOnlySpan<double> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            ulong eBits = BitConverter.DoubleToUInt64Bits(expected[i]);
            ulong aBits = BitConverter.DoubleToUInt64Bits(actual[i]);
            Assert.True(eBits == aBits, $"Double mismatch at index {i}: expected 0x{eBits:X16} ({expected[i]}), actual 0x{aBits:X16} ({actual[i]}).");
        }
    }

    private static void AssertFloatsBitEqual(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            uint eBits = BitConverter.SingleToUInt32Bits(expected[i]);
            uint aBits = BitConverter.SingleToUInt32Bits(actual[i]);
            Assert.True(eBits == aBits, $"Float mismatch at index {i}: expected 0x{eBits:X8} ({expected[i]}), actual 0x{aBits:X8} ({actual[i]}).");
        }
    }

    private static byte[] BuildSyntheticAlpDoubleStream(int count, byte bitWidth, long minInt, ulong[] deltas, (ushort Idx, ulong Bits)[] exceptions)
    {
        var values = new double[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = unchecked((long)((ulong)minInt + deltas[i]));
        }
        foreach (var (idx, bits) in exceptions)
        {
            values[idx] = BitConverter.UInt64BitsToDouble(bits);
        }
        var summary = AlpZoneMapSummary.ComputeSummary(values);

        int packedBytes = count == AlpCodec.BlockSize ? bitWidth * (AlpCodec.BlockSize / 8) : (int)(((long)count * bitWidth + 7L) >> 3);
        int totalBytes = AlpCodec.HeaderSize + 14 + packedBytes + exceptions.Length * 10;
        var buf = new byte[totalBytes];
        WriteHeader(buf, 1, count, summary);

        int pos = AlpCodec.HeaderSize;
        buf[pos++] = 0; // BlockMode.Alp
        buf[pos++] = 0; // e
        buf[pos++] = 0; // f
        buf[pos++] = bitWidth;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(pos, 8), minInt);
        pos += 8;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), (ushort)exceptions.Length);
        pos += 2;

        if (bitWidth == 64 && count == AlpCodec.BlockSize)
        {
            var lo = new uint[AlpCodec.BlockSize];
            var hi = new uint[AlpCodec.BlockSize];
            for (int i = 0; i < AlpCodec.BlockSize; i++)
            {
                lo[i] = (uint)deltas[i];
                hi[i] = (uint)(deltas[i] >> 32);
            }
            FastLanesTransposed1024.Pack1024(lo, buf.AsSpan(pos, 4096), 32);
            FastLanesTransposed1024.Pack1024(hi, buf.AsSpan(pos + 4096, 4096), 32);
            pos += 8192;
        }
        else if (bitWidth == 64)
        {
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(pos + i * 8, 8), deltas[i]);
            }
            pos += count * 8;
        }

        foreach (var (idx, bits) in exceptions)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), idx);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(pos + 2, 8), bits);
            pos += 10;
        }

        return buf;
    }

    private static byte[] BuildSyntheticAlpFloatStream(int count, byte bitWidth, int minInt, uint[] deltas, (ushort Idx, uint Bits)[] exceptions)
    {
        var values = new float[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = unchecked((int)((uint)minInt + deltas[i]));
        }
        foreach (var (idx, bits) in exceptions)
        {
            values[idx] = BitConverter.UInt32BitsToSingle(bits);
        }
        var summary = AlpZoneMapSummary.ComputeSummary(values);

        int packedBytes = count == AlpCodec.BlockSize ? bitWidth * (AlpCodec.BlockSize / 8) : (int)(((long)count * bitWidth + 7L) >> 3);
        int totalBytes = AlpCodec.HeaderSize + 10 + packedBytes + exceptions.Length * 6;
        var buf = new byte[totalBytes];
        WriteHeader(buf, 2, count, summary);

        int pos = AlpCodec.HeaderSize;
        buf[pos++] = 0; // BlockMode.Alp
        buf[pos++] = 0; // e
        buf[pos++] = 0; // f
        buf[pos++] = bitWidth;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(pos, 4), minInt);
        pos += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), (ushort)exceptions.Length);
        pos += 2;

        if (bitWidth == 32 && count == AlpCodec.BlockSize)
        {
            FastLanesTransposed1024.Pack1024(deltas, buf.AsSpan(pos, 4096), 32);
            pos += 4096;
        }
        else if (bitWidth == 32)
        {
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + i * 4, 4), deltas[i]);
            }
            pos += count * 4;
        }

        foreach (var (idx, bits) in exceptions)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), idx);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 2, 4), bits);
            pos += 6;
        }

        return buf;
    }

    private static void WriteHeader(byte[] buf, byte elemType, int count, AlpZoneMapSummary summary)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x31504C41u);
        buf[4] = elemType;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(5, 4), count);
        byte flags = 0;
        if (summary.HasAnyFinite) flags |= 1;
        if (summary.HasNaN) flags |= 2;
        if (summary.HasNonFinite) flags |= 4;
        buf[9] = flags;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(10, 8), BitConverter.DoubleToUInt64Bits(summary.Min));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(18, 8), BitConverter.DoubleToUInt64Bits(summary.Max));
    }

    private static void PackTightUInt32Local(ReadOnlySpan<uint> values, Span<byte> dst, int bitWidth)
    {
        dst.Clear();
        int bitPos = 0;
        for (int i = 0; i < values.Length; i++)
        {
            uint val = values[i];
            int remaining = bitWidth;
            int shift = 0;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitOff = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitOff);
                byte mask = (byte)((1 << take) - 1);
                dst[byteIdx] |= (byte)(((val >> shift) & mask) << bitOff);
                bitPos += take;
                shift += take;
                remaining -= take;
            }
        }
    }

    [Fact]
    public void FinancialDecimals_DoubleAndFloat_CompressStrongly_AndMatchSimdVsScalar()
    {
        const int n = 2500;
        var doubles = new double[n];
        var floats = new float[n];
        var rng = new Random(42);
        for (int i = 0; i < n; i++)
        {
            double price = Math.Round(100.0 + (rng.NextDouble() * 50.0) - 25.0, 2);
            doubles[i] = price;
            floats[i] = (float)price;
        }
        doubles[17] = -0.0;
        doubles[1024] = double.PositiveInfinity;
        doubles[2047] = BitConverter.UInt64BitsToDouble(0x7FF8000000000042UL);
        floats[17] = -0.0f;
        floats[1024] = float.NegativeInfinity;
        floats[2047] = BitConverter.UInt32BitsToSingle(0x7FC00042u);

        byte[] encD = AlpCodec.CompressDoubles(doubles);
        Assert.True(encD.Length < doubles.Length * sizeof(double) * 0.40, $"Expected strong ALP double compression (<40%), got {encD.Length} / {doubles.Length * 8}.");
        Assert.Equal(0, encD[AlpCodec.HeaderSize]); // BlockMode.Alp

        double[] decD = AlpCodec.DecompressDoubles(encD);
        var decDScalar = new double[n];
        Assert.Equal(n, AlpCodec.DecompressDoublesScalar(encD, decDScalar));
        AssertDoublesBitEqual(doubles, decD);
        AssertDoublesBitEqual(doubles, decDScalar);

        byte[] encF = AlpCodec.CompressFloats(floats);
        Assert.True(encF.Length < floats.Length * sizeof(float) * 0.60, $"Expected strong ALP float compression (<60%), got {encF.Length} / {floats.Length * 4}.");
        Assert.Equal(0, encF[AlpCodec.HeaderSize]); // BlockMode.Alp

        float[] decF = AlpCodec.DecompressFloats(encF);
        var decFScalar = new float[n];
        Assert.Equal(n, AlpCodec.DecompressFloatsScalar(encF, decFScalar));
        AssertFloatsBitEqual(floats, decF);
        AssertFloatsBitEqual(floats, decFScalar);
    }

    [Fact]
    public void HighEntropyScientificFloats_SelectsAlpRd_AndRoundTripsBitExact()
    {
        const int n = 2049;
        var doubles = new double[n];
        var floats = new float[n];
        for (int i = 0; i < n; i++)
        {
            double v = 1.0 + 0.25 * Math.Sin(i * 0.137) + 0.1 * Math.Cos(i * 0.031);
            doubles[i] = v;
            floats[i] = (float)v;
        }

        byte[] encD = AlpCodec.CompressDoubles(doubles);
        Assert.Equal(1, encD[AlpCodec.HeaderSize]); // BlockMode.AlpRd
        Assert.True(encD.Length < doubles.Length * sizeof(double) * 0.90);
        double[] decD = AlpCodec.DecompressDoubles(encD);
        var decDScalar = new double[n];
        AlpCodec.DecompressDoublesScalar(encD, decDScalar);
        AssertDoublesBitEqual(doubles, decD);
        AssertDoublesBitEqual(doubles, decDScalar);

        byte[] encF = AlpCodec.CompressFloats(floats);
        Assert.Equal(1, encF[AlpCodec.HeaderSize]); // BlockMode.AlpRd
        Assert.True(encF.Length < floats.Length * sizeof(float) * 0.90);
        float[] decF = AlpCodec.DecompressFloats(encF);
        var decFScalar = new float[n];
        AlpCodec.DecompressFloatsScalar(encF, decFScalar);
        AssertFloatsBitEqual(floats, decF);
        AssertFloatsBitEqual(floats, decFScalar);
    }

    [Theory]
    [InlineData(1, 0)] // leftCodeBits = 0
    [InlineData(2, 1)] // leftCodeBits = 1
    [InlineData(3, 2)] // leftCodeBits = 2
    [InlineData(5, 3)] // leftCodeBits = 3
    public void AlpRd_PartialTailBlocks_CoverAllLeftCodeBitWidths_DoubleAndFloat(int dictGroups, int expectedCodeBits)
    {
        _ = expectedCodeBits;
        const int n = 127; // Partial tail (< 1024)
        var rng = new Random(100 + dictGroups);

        // Build clustered high-entropy doubles with exact `dictGroups` distinct upper 16-bit prefixes.
        var doubles = new double[n];
        var floats = new float[n];
        double[] bases = [1.0, 2.0, 4.0, 8.0, 16.0];
        for (int i = 0; i < n; i++)
        {
            double b = bases[i % dictGroups];
            // Randomize mantissa heavily so ALP-RD always beats ALP.
            ulong mantissa = ((ulong)(uint)rng.Next() << 16) ^ (ulong)(uint)rng.Next();
            ulong dBits = (BitConverter.DoubleToUInt64Bits(b) & 0xFFFF_0000_0000_0000UL) | (mantissa & 0x0000_FFFF_FFFF_FFFFUL);
            doubles[i] = BitConverter.UInt64BitsToDouble(dBits);

            uint fBits = (BitConverter.SingleToUInt32Bits((float)b) & 0xFF80_0000u) | ((uint)rng.Next() & 0x007F_FFFFu);
            floats[i] = BitConverter.UInt32BitsToSingle(fBits);
        }

        byte[] encD = AlpCodec.CompressDoubles(doubles);
        Assert.Equal(1, encD[AlpCodec.HeaderSize]); // BlockMode.AlpRd on tail block
        var decD = AlpCodec.DecompressDoubles(encD);
        var decDS = new double[n];
        AlpCodec.DecompressDoublesScalar(encD, decDS);
        AssertDoublesBitEqual(doubles, decD);
        AssertDoublesBitEqual(doubles, decDS);

        byte[] encF = AlpCodec.CompressFloats(floats);
        Assert.Equal(1, encF[AlpCodec.HeaderSize]); // BlockMode.AlpRd on tail block
        var decF = AlpCodec.DecompressFloats(encF);
        var decFS = new float[n];
        AlpCodec.DecompressFloatsScalar(encF, decFS);
        AssertFloatsBitEqual(floats, decF);
        AssertFloatsBitEqual(floats, decFS);
    }

    [Fact]
    public void ConstantBlock_And_WideBitWidth_33To64_And_Float32_RoundTripExact()
    {
        // Constant block (bitWidth = 0)
        var constant = new double[1024];
        Array.Fill(constant, 42.25);
        byte[] encConst = AlpCodec.CompressDoubles(constant);
        Assert.Equal(AlpCodec.HeaderSize + 14, encConst.Length);
        Assert.Equal(0, encConst[AlpCodec.HeaderSize]);
        Assert.Equal(0, encConst[AlpCodec.HeaderSize + 3]); // bitWidth = 0
        AssertDoublesBitEqual(constant, AlpCodec.DecompressDoubles(encConst));

        // Encoder path for bitWidth in 33..63 (must select BlockMode.Alp!)
        var wide = new double[1024];
        for (int i = 0; i < wide.Length; i++)
        {
            wide[i] = (double)((long)i << 34); // spans 0 .. 1023 * 2^34 (~44 bits, exact in binary64)
        }
        byte[] encWide = AlpCodec.CompressDoubles(wide);
        Assert.Equal(0, encWide[AlpCodec.HeaderSize]); // BlockMode.Alp
        Assert.InRange(encWide[AlpCodec.HeaderSize + 3], 33, 63);
        var decWide = AlpCodec.DecompressDoubles(encWide);
        var decWideScalar = new double[wide.Length];
        AlpCodec.DecompressDoublesScalar(encWide, decWideScalar);
        AssertDoublesBitEqual(wide, decWide);
        AssertDoublesBitEqual(wide, decWideScalar);

        // Synthetic wire test for bitWidth == 64 (full 1024 + tail 17)
        foreach (int len in new[] { 1024, 17 })
        {
            var deltas = new ulong[len];
            for (int i = 0; i < len; i++) deltas[i] = (ulong)i * 0x0010_0000_0000_0001UL;
            deltas[0] = 0UL;
            deltas[^1] = ulong.MaxValue;
            var expected = new double[len];
            for (int i = 0; i < len; i++) expected[i] = unchecked((long)((ulong)long.MinValue + deltas[i]));
            var synth = BuildSyntheticAlpDoubleStream(len, 64, long.MinValue, deltas, []);
            var gotSimd = AlpCodec.DecompressDoubles(synth);
            var gotScalar = new double[len];
            AlpCodec.DecompressDoublesScalar(synth, gotScalar);
            AssertDoublesBitEqual(expected, gotSimd);
            AssertDoublesBitEqual(expected, gotScalar);
        }

        // Synthetic wire test for Float32 bitWidth == 32 (full 1024 + tail 17)
        foreach (int len in new[] { 1024, 17 })
        {
            var deltas = new uint[len];
            for (int i = 0; i < len; i++) deltas[i] = (uint)i * 0x0101_0001u;
            deltas[0] = 0u;
            deltas[^1] = uint.MaxValue;
            var expected = new float[len];
            for (int i = 0; i < len; i++) expected[i] = unchecked((int)((uint)int.MinValue + deltas[i]));
            var synth = BuildSyntheticAlpFloatStream(len, 32, int.MinValue, deltas, []);
            var gotSimd = AlpCodec.DecompressFloats(synth);
            var gotScalar = new float[len];
            AlpCodec.DecompressFloatsScalar(synth, gotScalar);
            AssertFloatsBitEqual(expected, gotSimd);
            AssertFloatsBitEqual(expected, gotScalar);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(63)]
    [InlineData(65)]
    [InlineData(127)]
    [InlineData(257)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(2048)]
    [InlineData(2049)]
    public void PrimeAndBoundaryLengths_RoundTripBitExact(int length)
    {
        var doubles = new double[length];
        var floats = new float[length];
        for (int i = 0; i < length; i++)
        {
            double v = ((i % 19) - 9) * 0.125;
            doubles[i] = v;
            floats[i] = (float)v;
        }
        if (length > 0)
        {
            doubles[0] = -0.0;
            floats[0] = -0.0f;
        }

        byte[] encD = AlpCodec.CompressDoubles(doubles);
        Assert.Equal(length, AlpCodec.ReadElementCount(encD));
        Assert.True(encD.Length <= AlpCodec.GetMaxCompressedByteCountDoubles(length));
        var decD = AlpCodec.DecompressDoubles(encD);
        var decDS = new double[length];
        Assert.Equal(length, AlpCodec.DecompressDoublesScalar(encD, decDS));
        AssertDoublesBitEqual(doubles, decD);
        AssertDoublesBitEqual(doubles, decDS);

        byte[] encF = AlpCodec.CompressFloats(floats);
        Assert.Equal(length, AlpCodec.ReadElementCount(encF));
        Assert.True(encF.Length <= AlpCodec.GetMaxCompressedByteCountFloats(length));
        var decF = AlpCodec.DecompressFloats(encF);
        var decFS = new float[length];
        Assert.Equal(length, AlpCodec.DecompressFloatsScalar(encF, decFS));
        AssertFloatsBitEqual(floats, decF);
        AssertFloatsBitEqual(floats, decFS);
    }

    [Fact]
    public void EmptyStreams_And_SpanOverloads_EnforceBoundsAndRejectOverlaps()
    {
        // Empty double & float streams across all overloads
        byte[] emptyD = AlpCodec.CompressDoubles([]);
        byte[] emptyF = AlpCodec.CompressFloats([]);
        Assert.Empty(AlpCodec.DecompressDoubles(emptyD));
        Assert.Empty(AlpCodec.DecompressFloats(emptyF));
        Assert.Equal(0, AlpCodec.DecompressDoubles(emptyD, Span<double>.Empty));
        Assert.Equal(0, AlpCodec.DecompressDoublesScalar(emptyD, Span<double>.Empty));
        Assert.Equal(0, AlpCodec.DecompressFloats(emptyF, Span<float>.Empty));
        Assert.Equal(0, AlpCodec.DecompressFloatsScalar(emptyF, Span<float>.Empty));

        // Empty with trailing byte rejected on all overloads
        byte[] emptyTrailingD = new byte[emptyD.Length + 1];
        emptyD.CopyTo(emptyTrailingD, 0);
        byte[] emptyTrailingF = new byte[emptyF.Length + 1];
        emptyF.CopyTo(emptyTrailingF, 0);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(emptyTrailingD));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(emptyTrailingF));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(emptyTrailingD, Span<double>.Empty));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloatsScalar(emptyTrailingF, Span<float>.Empty));

        // Wrong-type rejection across all Span and *Scalar overloads
        var dBuf = new double[4];
        var fBuf = new float[4];
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(emptyF, dBuf));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoublesScalar(emptyF, dBuf));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(emptyD, fBuf));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloatsScalar(emptyD, fBuf));

        // Destination too small across all 6 Span overloads
        var srcD = new double[] { 1.25, 2.5, 3.75 };
        var srcF = new float[] { 1.25f, 2.5f, 3.75f };
        byte[] encD = AlpCodec.CompressDoubles(srcD);
        byte[] encF = AlpCodec.CompressFloats(srcF);

        Assert.Throws<ArgumentException>(() => AlpCodec.CompressDoubles(srcD, new byte[AlpCodec.HeaderSize - 1]));
        Assert.Throws<ArgumentException>(() => AlpCodec.CompressDoubles(srcD, new byte[AlpCodec.HeaderSize + 1]));
        Assert.Throws<ArgumentException>(() => AlpCodec.CompressFloats(srcF, new byte[AlpCodec.HeaderSize - 1]));
        Assert.Throws<ArgumentException>(() => AlpCodec.CompressFloats(srcF, new byte[AlpCodec.HeaderSize + 1]));
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressDoubles(encD, new double[2]));
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressDoublesScalar(encD, new double[2]));
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressFloats(encF, new float[2]));
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressFloatsScalar(encF, new float[2]));

        // Overlapping source/destination rejected across all 6 Span overloads
        byte[] shared = new byte[128];
        Assert.Throws<ArgumentException>(() => AlpCodec.CompressDoubles(MemoryMarshal.Cast<byte, double>(shared).Slice(0, 3), shared));
        Assert.Throws<ArgumentException>(() => AlpCodec.CompressFloats(MemoryMarshal.Cast<byte, float>(shared).Slice(0, 3), shared));
        encD.CopyTo(shared, 0);
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressDoubles(shared.AsSpan(0, encD.Length), MemoryMarshal.Cast<byte, double>(shared.AsSpan()).Slice(0, 3)));
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressDoublesScalar(shared.AsSpan(0, encD.Length), MemoryMarshal.Cast<byte, double>(shared.AsSpan()).Slice(0, 3)));
        encF.CopyTo(shared, 0);
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressFloats(shared.AsSpan(0, encF.Length), MemoryMarshal.Cast<byte, float>(shared.AsSpan()).Slice(0, 3)));
        Assert.Throws<ArgumentException>(() => AlpCodec.DecompressFloatsScalar(shared.AsSpan(0, encF.Length), MemoryMarshal.Cast<byte, float>(shared.AsSpan()).Slice(0, 3)));
    }

    [Fact]
    public void PathologicalIeee754Bits_PreservedExactly_InAlpExceptionsAndRaw()
    {
        ulong[] specialBits =
        [
            0x0000000000000000UL, // +0.0
            0x8000000000000000UL, // -0.0
            0x7FF0000000000000UL, // +Inf
            0xFFF0000000000000UL, // -Inf
            0x7FF8000000000001UL, // qNaN payload 1
            0xFFF8000000000420UL, // negative qNaN payload
            0x7FF0000000000001UL, // sNaN bits
            0x0000000000000001UL, // double.Epsilon
            0xFFEFFFFFFFFFFFFFUL, // double.MinValue
            0x7FEFFFFFFFFFFFFFUL, // double.MaxValue
        ];

        // Force BlockMode.Alp with all special patterns embedded as exceptions
        var alpDoubles = new double[1024];
        for (int i = 0; i < alpDoubles.Length; i++) alpDoubles[i] = Math.Round((i % 20) * 0.25, 2);
        for (int i = 0; i < specialBits.Length; i++)
        {
            alpDoubles[i * 10] = BitConverter.UInt64BitsToDouble(specialBits[i]);
        }
        byte[] encAlpD = AlpCodec.CompressDoubles(alpDoubles);
        Assert.Equal(0, encAlpD[AlpCodec.HeaderSize]); // BlockMode.Alp
        var decAlpDS = new double[1024];
        AlpCodec.DecompressDoublesScalar(encAlpD, decAlpDS);
        AssertDoublesBitEqual(alpDoubles, AlpCodec.DecompressDoubles(encAlpD));
        AssertDoublesBitEqual(alpDoubles, decAlpDS);

        // Mixed +0.0 / -0.0 constant-zero block
        var zeros = new double[1024];
        zeros[512] = -0.0;
        byte[] encZeros = AlpCodec.CompressDoubles(zeros);
        Assert.Equal(0, encZeros[AlpCodec.HeaderSize]);
        AssertDoublesBitEqual(zeros, AlpCodec.DecompressDoubles(encZeros));

        uint[] specialFloatBits =
        [
            0x00000000u, 0x80000000u, 0x7F800000u, 0xFF800000u, 0x7FC00001u,
            0xFFC00123u, 0x7F800001u, 0x00000001u, 0xFF7FFFFFu, 0x7F7FFFFFu
        ];
        var alpFloats = new float[1024];
        for (int i = 0; i < alpFloats.Length; i++) alpFloats[i] = (i % 20) * 0.25f;
        for (int i = 0; i < specialFloatBits.Length; i++)
        {
            alpFloats[i * 10] = BitConverter.UInt32BitsToSingle(specialFloatBits[i]);
        }
        byte[] encAlpF = AlpCodec.CompressFloats(alpFloats);
        Assert.Equal(0, encAlpF[AlpCodec.HeaderSize]); // BlockMode.Alp
        var decAlpFS = new float[1024];
        AlpCodec.DecompressFloatsScalar(encAlpF, decAlpFS);
        AssertFloatsBitEqual(alpFloats, AlpCodec.DecompressFloats(encAlpF));
        AssertFloatsBitEqual(alpFloats, decAlpFS);
    }

    [Fact]
    public void CryptographicRandomBits_FallsBackToRawCap_AndRejectsTruncation()
    {
        var rawDoubleBytes = RandomNumberGenerator.GetBytes(1025 * sizeof(double));
        var doubles = new double[1025];
        Buffer.BlockCopy(rawDoubleBytes, 0, doubles, 0, rawDoubleBytes.Length);

        byte[] encD = AlpCodec.CompressDoubles(doubles);
        Assert.True(encD.Length <= AlpCodec.GetMaxCompressedByteCountDoubles(doubles.Length));
        Assert.Equal(2, encD[AlpCodec.HeaderSize]); // BlockMode.Raw
        AssertDoublesBitEqual(doubles, AlpCodec.DecompressDoubles(encD));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(encD.AsSpan(0, encD.Length - 1)));

        var rawFloatBytes = RandomNumberGenerator.GetBytes(1025 * sizeof(float));
        var floats = new float[1025];
        Buffer.BlockCopy(rawFloatBytes, 0, floats, 0, rawFloatBytes.Length);

        byte[] encF = AlpCodec.CompressFloats(floats);
        Assert.True(encF.Length <= AlpCodec.GetMaxCompressedByteCountFloats(floats.Length));
        Assert.Equal(2, encF[AlpCodec.HeaderSize]); // BlockMode.Raw
        AssertFloatsBitEqual(floats, AlpCodec.DecompressFloats(encF));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(encF.AsSpan(0, encF.Length - 1)));
    }

    [Fact]
    public void ReadZoneMap_MatchesAlpZoneMapSummary_AndRejectsMalformedHeaders()
    {
        double[][] cases =
        [
            [],
            [double.NaN, double.PositiveInfinity],
            [-0.0, 0.0],
            [1.5, -2.5, 9.25],
            [1.5, double.NaN, 9.25],
            [1.5, double.NegativeInfinity, 9.25],
        ];

        foreach (var data in cases)
        {
            byte[] enc = AlpCodec.CompressDoubles(data);
            var expected = AlpZoneMapSummary.ComputeSummary(data);
            var actual = AlpCodec.ReadZoneMap(enc);

            Assert.Equal(expected.HasAnyFinite, actual.HasAnyFinite);
            Assert.Equal(expected.HasNaN, actual.HasNaN);
            Assert.Equal(expected.HasNonFinite, actual.HasNonFinite);
            Assert.Equal(BitConverter.DoubleToUInt64Bits(expected.Min), BitConverter.DoubleToUInt64Bits(actual.Min));
            Assert.Equal(BitConverter.DoubleToUInt64Bits(expected.Max), BitConverter.DoubleToUInt64Bits(actual.Max));
            Assert.Equal(expected.CanPruneRange(100.0, 200.0), actual.CanPruneRange(100.0, 200.0));
        }

        // Malformed header checks via ReadZoneMap / ReadElementCount
        byte[] valid = AlpCodec.CompressDoubles([1.25, 2.5]);
        Assert.Throws<InvalidDataException>(() => AlpCodec.ReadZoneMap(valid.AsSpan(0, 10)));
        Assert.Throws<InvalidDataException>(() => AlpCodec.ReadElementCount(valid.AsSpan(0, 10)));

        byte[] allZeroFlagsNonEmpty = (byte[])valid.Clone();
        allZeroFlagsNonEmpty[9] = 0x00;
        BinaryPrimitives.WriteUInt64LittleEndian(allZeroFlagsNonEmpty.AsSpan(10, 8), BitConverter.DoubleToUInt64Bits(double.NaN));
        BinaryPrimitives.WriteUInt64LittleEndian(allZeroFlagsNonEmpty.AsSpan(18, 8), BitConverter.DoubleToUInt64Bits(double.NaN));
        Assert.Throws<InvalidDataException>(() => AlpCodec.ReadZoneMap(allZeroFlagsNonEmpty));

        byte[] invertedZero = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(invertedZero.AsSpan(10, 8), BitConverter.DoubleToUInt64Bits(+0.0));
        BinaryPrimitives.WriteUInt64LittleEndian(invertedZero.AsSpan(18, 8), BitConverter.DoubleToUInt64Bits(-0.0));
        Assert.Throws<InvalidDataException>(() => AlpCodec.ReadZoneMap(invertedZero));

        byte[] minGtMax = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(minGtMax.AsSpan(10, 8), BitConverter.DoubleToUInt64Bits(10.0));
        BinaryPrimitives.WriteUInt64LittleEndian(minGtMax.AsSpan(18, 8), BitConverter.DoubleToUInt64Bits(1.0));
        Assert.Throws<InvalidDataException>(() => AlpCodec.ReadZoneMap(minGtMax));

        byte[] emptyWithFlag = AlpCodec.CompressDoubles([]);
        emptyWithFlag[9] = 0x04;
        Assert.Throws<InvalidDataException>(() => AlpCodec.ReadZoneMap(emptyWithFlag));

        // Float32 non-exact double bound in header rejected
        byte[] fBadBound = AlpCodec.CompressFloats([1.0f, 2.0f]);
        BinaryPrimitives.WriteUInt64LittleEndian(fBadBound.AsSpan(10, 8), BitConverter.DoubleToUInt64Bits(1.0000000001));
        Assert.Throws<InvalidDataException>(() => AlpCodec.ReadZoneMap(fBadBound));
    }

    [Fact]
    public void AdversarialMalformedHeaders_AndSpoofedCounts_ThrowInvalidDataException()
    {
        byte[] valid = AlpCodec.CompressDoubles([1.25, 2.5, 3.75]);

        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badMagic));

        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(valid));
        byte[] badType = (byte[])valid.Clone();
        badType[4] = 9;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badType));

        byte[] negCount = (byte[])valid.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(negCount.AsSpan(5, 4), -5);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(negCount));

        byte[] badFlags = (byte[])valid.Clone();
        badFlags[9] |= 0x80;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badFlags));

        byte[] badNanFlag = (byte[])valid.Clone();
        badNanFlag[9] = 0x03;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badNanFlag));

        byte[] badBounds = (byte[])valid.Clone();
        badBounds[9] = 0x00;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badBounds));

        // Spoofed huge count on tiny buffer rejected BEFORE allocation and before mutating Span dst
        byte[] spoofed = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(spoofed.AsSpan(0, 4), 0x31504C41u);
        spoofed[4] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(spoofed.AsSpan(5, 4), 50_000_000);
        spoofed[9] = 0x01;
        BinaryPrimitives.WriteUInt64LittleEndian(spoofed.AsSpan(10, 8), BitConverter.DoubleToUInt64Bits(0.0));
        BinaryPrimitives.WriteUInt64LittleEndian(spoofed.AsSpan(18, 8), BitConverter.DoubleToUInt64Bits(1.0));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(spoofed));

        // Truncated second block must fail BEFORE mutating destination[0]
        var twoBlocks = new double[1025];
        for (int i = 0; i < twoBlocks.Length; i++) twoBlocks[i] = 1.0;
        byte[] encTwo = AlpCodec.CompressDoubles(twoBlocks);
        double[] dstGuard = new double[1025];
        dstGuard[0] = 999.0;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(encTwo.AsSpan(0, AlpCodec.HeaderSize + 15), dstGuard));
        Assert.Equal(999.0, dstGuard[0]);

        for (int len = 0; len < valid.Length; len++)
        {
            Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(valid.AsSpan(0, len)));
        }

        byte[] trailing = new byte[valid.Length + 1];
        valid.CopyTo(trailing, 0);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(trailing));

        byte[] badMode = (byte[])valid.Clone();
        badMode[AlpCodec.HeaderSize] = 3;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badMode));

        Assert.Throws<ArgumentOutOfRangeException>(() => AlpCodec.DecompressDoubles(valid, maxElements: -1));
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(valid, maxElements: 2));
    }

    [Fact]
    public void AdversarialCorruptedAlpAndAlpRdBlocks_DoubleAndFloat_ThrowInvalidDataException()
    {
        // --- ALP Double ---
        var decimals = new double[1024];
        for (int i = 0; i < decimals.Length; i++) decimals[i] = Math.Round(i * 0.01, 2);
        decimals[5] = double.NaN;
        decimals[10] = double.PositiveInfinity;
        byte[] alpD = AlpCodec.CompressDoubles(decimals);
        Assert.Equal(0, alpD[AlpCodec.HeaderSize]);

        byte[] dBadE = (byte[])alpD.Clone();
        dBadE[AlpCodec.HeaderSize + 1] = 19;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(dBadE));

        byte[] dBadF = (byte[])alpD.Clone();
        dBadF[AlpCodec.HeaderSize + 2] = (byte)(dBadF[AlpCodec.HeaderSize + 1] + 1);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(dBadF));

        byte[] dBadBw = (byte[])alpD.Clone();
        dBadBw[AlpCodec.HeaderSize + 3] = 65;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(dBadBw));

        byte[] dBadExcCount = (byte[])alpD.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(dBadExcCount.AsSpan(AlpCodec.HeaderSize + 12, 2), 1025);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(dBadExcCount));

        int dExcStart = alpD.Length - 20;
        byte[] dNonInc = (byte[])alpD.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(dNonInc.AsSpan(dExcStart, 2), 10);
        BinaryPrimitives.WriteUInt16LittleEndian(dNonInc.AsSpan(dExcStart + 10, 2), 5);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(dNonInc));

        byte[] dDup = (byte[])alpD.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(dDup.AsSpan(dExcStart + 10, 2), 5);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(dDup));

        byte[] dOob = (byte[])alpD.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(dOob.AsSpan(dExcStart + 10, 2), 1024);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(dOob));

        // --- ALP Float ---
        var fDecimals = new float[1024];
        for (int i = 0; i < fDecimals.Length; i++) fDecimals[i] = i * 0.25f;
        fDecimals[5] = float.NaN;
        fDecimals[10] = float.PositiveInfinity;
        byte[] alpF = AlpCodec.CompressFloats(fDecimals);
        Assert.Equal(0, alpF[AlpCodec.HeaderSize]);

        byte[] fBadE = (byte[])alpF.Clone();
        fBadE[AlpCodec.HeaderSize + 1] = 11;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(fBadE));

        byte[] fBadF = (byte[])alpF.Clone();
        fBadF[AlpCodec.HeaderSize + 2] = (byte)(fBadF[AlpCodec.HeaderSize + 1] + 1);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(fBadF));

        byte[] fBadBw = (byte[])alpF.Clone();
        fBadBw[AlpCodec.HeaderSize + 3] = 33;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(fBadBw));

        byte[] fBadExcCount = (byte[])alpF.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(fBadExcCount.AsSpan(AlpCodec.HeaderSize + 8, 2), 1025);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(fBadExcCount));

        int fExcStart = alpF.Length - 12;
        byte[] fNonInc = (byte[])alpF.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(fNonInc.AsSpan(fExcStart, 2), 10);
        BinaryPrimitives.WriteUInt16LittleEndian(fNonInc.AsSpan(fExcStart + 6, 2), 5);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(fNonInc));

        byte[] fOob = (byte[])alpF.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(fOob.AsSpan(fExcStart + 6, 2), 1024);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(fOob));

        // --- ALP-RD Double ---
        var sciD = new double[1024];
        for (int i = 0; i < sciD.Length; i++) sciD[i] = 1.0 + 0.25 * Math.Sin(i * 0.137);
        byte[] rdD = AlpCodec.CompressDoubles(sciD);
        Assert.Equal(1, rdD[AlpCodec.HeaderSize]);

        byte[] rdBadLow = (byte[])rdD.Clone();
        rdBadLow[AlpCodec.HeaderSize + 1] = 47;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(rdBadLow));

        byte[] rdBadHigh = (byte[])rdD.Clone();
        rdBadHigh[AlpCodec.HeaderSize + 1] = 57;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(rdBadHigh));

        byte[] rdBadDictLow = (byte[])rdD.Clone();
        rdBadDictLow[AlpCodec.HeaderSize + 2] = 0;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(rdBadDictLow));

        byte[] rdBadDictHigh = (byte[])rdD.Clone();
        rdBadDictHigh[AlpCodec.HeaderSize + 2] = 9;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(rdBadDictHigh));

        byte[] rdBadExc = (byte[])rdD.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(rdBadExc.AsSpan(AlpCodec.HeaderSize + 3, 2), 1025);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(rdBadExc));

        // --- ALP-RD Float ---
        var sciF = new float[1024];
        for (int i = 0; i < sciF.Length; i++) sciF[i] = (float)(1.0 + 0.25 * Math.Sin(i * 0.137));
        byte[] rdF = AlpCodec.CompressFloats(sciF);
        Assert.Equal(1, rdF[AlpCodec.HeaderSize]);

        byte[] rdFBadLow = (byte[])rdF.Clone();
        rdFBadLow[AlpCodec.HeaderSize + 1] = 19;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(rdFBadLow));

        byte[] rdFBadHigh = (byte[])rdF.Clone();
        rdFBadHigh[AlpCodec.HeaderSize + 1] = 27;
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(rdFBadHigh));

        // Non-canonical upper bits in Float32 ALP-RD dictionary entry rejected
        byte[] rdFNonCanon = (byte[])rdF.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(rdFNonCanon.AsSpan(AlpCodec.HeaderSize + 5, 2), 0xFFFF);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(rdFNonCanon));

        // Out-of-range dictCode >= dictCount on full 1024-block (Double & Float)
        byte[] badCode1024D = CraftAlpRdBadCodeStream(elemType: 1, count: 1024, rightBits: 50, dictCount: 3, badCode: 3);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badCode1024D));
        byte[] badCode1024F = CraftAlpRdBadCodeStream(elemType: 2, count: 1024, rightBits: 22, dictCount: 3, badCode: 3);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(badCode1024F));

        // Out-of-range dictCode >= dictCount on partial tail block (Double & Float)
        byte[] badCodeTailD = CraftAlpRdBadCodeStream(elemType: 1, count: 17, rightBits: 50, dictCount: 3, badCode: 3);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressDoubles(badCodeTailD));
        byte[] badCodeTailF = CraftAlpRdBadCodeStream(elemType: 2, count: 17, rightBits: 22, dictCount: 3, badCode: 3);
        Assert.Throws<InvalidDataException>(() => AlpCodec.DecompressFloats(badCodeTailF));
    }

    private static byte[] CraftAlpRdBadCodeStream(byte elemType, int count, byte rightBits, byte dictCount, uint badCode)
    {
        int leftCodeBits = dictCount <= 1 ? 0 : (dictCount <= 2 ? 1 : (dictCount <= 4 ? 2 : 3));
        int leftBytes = count == 1024 ? leftCodeBits * 128 : (int)(((long)count * leftCodeBits + 7) >> 3);
        int rightBytes = count == 1024 ? rightBits * 128 : (int)(((long)count * rightBits + 7) >> 3);

        var buf = new byte[AlpCodec.HeaderSize + 5 + dictCount * 2 + leftBytes + rightBytes];
        WriteHeader(buf, elemType, count, new AlpZoneMapSummary(0.0, 1.0, true, false, false));

        int pos = AlpCodec.HeaderSize;
        buf[pos++] = 1; // BlockMode.AlpRd
        buf[pos++] = rightBits;
        buf[pos++] = dictCount;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), 0); // excCount
        pos += 2;
        pos += dictCount * 2; // valid zero dict entries

        var codeWords = new uint[count];
        codeWords[0] = badCode; // >= dictCount
        if (count == 1024)
        {
            FastLanesTransposed1024.Pack1024(codeWords, buf.AsSpan(pos, leftBytes), leftCodeBits);
        }
        else
        {
            PackTightUInt32Local(codeWords, buf.AsSpan(pos, leftBytes), leftCodeBits);
        }
        return buf;
    }
}
