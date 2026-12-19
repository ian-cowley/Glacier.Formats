using System;
using CsCheck;
using Glacier.Formats.Encoding;
using Xunit;

namespace Glacier.Formats.Tests;

public sealed class Net10SimdCrossIsaParityTests
{
    [Fact]
    public void Capabilities_ReportValidValues()
    {
        int sveLanes = FormatsSimdCapabilities.GetSve32BitLaneCount();
        if (FormatsSimdCapabilities.IsArmSveSupported)
        {
            Assert.True(sveLanes >= 4 && (sveLanes & (sveLanes - 1)) == 0);
        }
        else
        {
            Assert.Equal(0, sveLanes);
        }
    }

    [Fact]
    public void CsCheck_FastLanesBitUnpacker16_AllBitWidthsAndShortBuffers_MatchAllTiers()
    {
        Gen.Select(Gen.Int[1, 32], Gen.Bool)
            .SelectMany(cfg =>
            {
                int w = cfg.Item1;
                int minBytes = (16 * w + 7) >> 3;
                int bufLen = cfg.Item2 ? minBytes : Math.Max(64, minBytes);
                return Gen.Select(Gen.Const(w), Gen.Const(minBytes), Gen.Byte.Array[bufLen]);
            })
            .Sample(t =>
            {
                var (w, minBytes, packed) = t;
                var expected = new uint[16];
                var disp = new uint[16];
                var v512 = new uint[16];
                var v256 = new uint[16];
                var adv = new uint[16];
                var sve = new uint[16];
                var tblRef = new uint[16];

                FastLanesBitUnpacker.Unpack16_Scalar(packed, expected, w);
                FastLanesBitUnpacker.Unpack16(packed, disp, w);
                FastLanesBitUnpacker.Unpack16_Vector512(packed, v512, w, minBytes);
                FastLanesBitUnpacker.Unpack16_Vector256(packed, v256, w, minBytes);
                FastLanesBitUnpacker.Unpack16_AdvSimd(packed, adv, w, minBytes);
                FastLanesBitUnpacker.Unpack16_Sve(packed, sve, w, minBytes);
                FastLanesBitUnpacker.Unpack16_BytePermReference(packed, tblRef, w, minBytes);

                return expected.AsSpan().SequenceEqual(disp)
                    && expected.AsSpan().SequenceEqual(v512)
                    && expected.AsSpan().SequenceEqual(v256)
                    && expected.AsSpan().SequenceEqual(adv)
                    && expected.AsSpan().SequenceEqual(sve)
                    && expected.AsSpan().SequenceEqual(tblRef);
            }, iter: 120, seed: "000000000063");

        // Exhaustive deterministic sweep across every bit-width 1..32 with short exact buffer.
        for (int w = 1; w <= 32; w++)
        {
            int minBytes = (16 * w + 7) >> 3;
            var packed = new byte[minBytes];
            for (int i = 0; i < packed.Length; i++) packed[i] = (byte)((i * 37 + w * 13 + 0xA5) & 0xFF);
            var expected = new uint[16];
            var tblRef = new uint[16];
            var adv = new uint[16];
            var sve = new uint[16];
            FastLanesBitUnpacker.Unpack16_Scalar(packed, expected, w);
            FastLanesBitUnpacker.Unpack16_BytePermReference(packed, tblRef, w, minBytes);
            FastLanesBitUnpacker.Unpack16_AdvSimd(packed, adv, w, minBytes);
            FastLanesBitUnpacker.Unpack16_Sve(packed, sve, w, minBytes);
            Assert.Equal(expected, tblRef);
            Assert.Equal(expected, adv);
            Assert.Equal(expected, sve);
        }
    }

    [Fact]
    public void CsCheck_FastLanesBitUnpacker64_AllBitWidthsAndShortBuffers_MatchAllTiers()
    {
        Gen.Select(Gen.Int[1, 64], Gen.Bool)
            .SelectMany(cfg =>
            {
                int w = cfg.Item1;
                int minBytes = (8 * w + 7) >> 3;
                int bufLen = cfg.Item2 ? minBytes : Math.Max(64, minBytes);
                return Gen.Select(Gen.Const(w), Gen.Const(minBytes), Gen.Byte.Array[bufLen]);
            })
            .Sample(t =>
            {
                var (w, minBytes, packed) = t;
                var expected = new ulong[8];
                var disp = new ulong[8];
                var v512 = new ulong[8];
                var v256 = new ulong[8];
                var adv = new ulong[8];
                var sve = new ulong[8];
                var tblRef = new ulong[8];

                FastLanesBitUnpacker.Unpack8_64_Scalar(packed, expected, w);
                FastLanesBitUnpacker.Unpack8Lanes64(packed, disp, w);
                FastLanesBitUnpacker.Unpack8_64_Vector512(packed, v512, w, minBytes);
                FastLanesBitUnpacker.Unpack8_64_Vector256(packed, v256, w, minBytes);
                FastLanesBitUnpacker.Unpack8_64_AdvSimd(packed, adv, w, minBytes);
                FastLanesBitUnpacker.Unpack8_64_Sve(packed, sve, w, minBytes);
                FastLanesBitUnpacker.Unpack8_64_BytePermReference(packed, tblRef, w, minBytes);

                return expected.AsSpan().SequenceEqual(disp)
                    && expected.AsSpan().SequenceEqual(v512)
                    && expected.AsSpan().SequenceEqual(v256)
                    && expected.AsSpan().SequenceEqual(adv)
                    && expected.AsSpan().SequenceEqual(sve)
                    && expected.AsSpan().SequenceEqual(tblRef);
            }, iter: 120, seed: "000000000064");

        // Exhaustive deterministic sweep across every bit-width 1..64 with short exact buffer.
        for (int w = 1; w <= 64; w++)
        {
            int minBytes = (8 * w + 7) >> 3;
            var packed = new byte[minBytes];
            for (int i = 0; i < packed.Length; i++) packed[i] = (byte)((i * 53 + w * 17 + 0x5A) & 0xFF);
            var expected = new ulong[8];
            var tblRef = new ulong[8];
            var adv = new ulong[8];
            var sve = new ulong[8];
            FastLanesBitUnpacker.Unpack8_64_Scalar(packed, expected, w);
            FastLanesBitUnpacker.Unpack8_64_BytePermReference(packed, tblRef, w, minBytes);
            FastLanesBitUnpacker.Unpack8_64_AdvSimd(packed, adv, w, minBytes);
            FastLanesBitUnpacker.Unpack8_64_Sve(packed, sve, w, minBytes);
            Assert.Equal(expected, tblRef);
            Assert.Equal(expected, adv);
            Assert.Equal(expected, sve);
        }
    }

    [Fact]
    public void FastLanesTransposed1024_AllBitWidths_MatchAllTiers()
    {
        var input = new uint[FastLanesTransposed1024.BlockSize];
        var packed = new byte[FastLanesTransposed1024.GetPackedByteLength(32)];
        var exp = new uint[FastLanesTransposed1024.BlockSize];
        var disp = new uint[FastLanesTransposed1024.BlockSize];
        var v512 = new uint[FastLanesTransposed1024.BlockSize];
        var v256 = new uint[FastLanesTransposed1024.BlockSize];
        var v128 = new uint[FastLanesTransposed1024.BlockSize];
        var sve = new uint[FastLanesTransposed1024.BlockSize];

        for (int i = 0; i < input.Length; i++)
        {
            input[i] = (uint)(i * 2654435761u ^ 0xDEADBEEFu);
        }

        for (int w = 0; w <= 32; w++)
        {
            int len = FastLanesTransposed1024.GetPackedByteLength(w);
            Span<byte> slice = packed.AsSpan(0, len);
            FastLanesTransposed1024.Pack1024(input, slice, w);

            FastLanesTransposed1024.Unpack1024Scalar(slice, exp, w);
            FastLanesTransposed1024.Unpack1024(slice, disp, w);
            FastLanesTransposed1024.Unpack1024Vector512(slice, v512, w);
            FastLanesTransposed1024.Unpack1024Vector256(slice, v256, w);
            FastLanesTransposed1024.Unpack1024Vector128(slice, v128, w);
            FastLanesTransposed1024.Unpack1024Sve(slice, sve, w);

            Assert.Equal(exp, disp);
            Assert.Equal(exp, v512);
            Assert.Equal(exp, v256);
            Assert.Equal(exp, v128);
            Assert.Equal(exp, sve);
        }
    }

    [Fact]
    public void CsCheck_AlpZoneMapSummary_MatchesScalarBitExact()
    {
        var floatGen = Gen.OneOf(
            Gen.Float[-1e6f, 1e6f],
            Gen.OneOf(
                -0.0f,
                +0.0f,
                float.NaN,
                BitConverter.UInt32BitsToSingle(0x7FC01234u),
                BitConverter.UInt32BitsToSingle(0xFFC01234u),
                BitConverter.UInt32BitsToSingle(0x7F800001u), // sNaN
                float.MaxValue,
                -float.MaxValue,
                float.PositiveInfinity,
                float.NegativeInfinity,
                float.Epsilon,
                -float.Epsilon));
        var doubleGen = Gen.OneOf(
            Gen.Double[-1e12, 1e12],
            Gen.OneOf(
                -0.0,
                +0.0,
                double.NaN,
                BitConverter.UInt64BitsToDouble(0x7FF8000012345678UL),
                BitConverter.UInt64BitsToDouble(0xFFF8000012345678UL),
                BitConverter.UInt64BitsToDouble(0x7FF0000000000001UL), // sNaN
                double.MaxValue,
                -double.MaxValue,
                double.PositiveInfinity,
                double.NegativeInfinity,
                double.Epsilon,
                -double.Epsilon));
        var lenGen = Gen.OneOf(Gen.OneOf(0, 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 33, 127, 257, 1025), Gen.Int[0, 300]);

        // Verify signed-zero and NaN blocks do not falsely prune.
        float[] signedZeros = [-0.0f, +0.0f, -0.0f, +0.0f, -0.0f, +0.0f, -0.0f, +0.0f, -0.0f];
        var szSum = AlpZoneMapSummary.ComputeSummary(signedZeros);
        Assert.Equal(BitConverter.DoubleToInt64Bits(-0.0), BitConverter.DoubleToInt64Bits(szSum.Min));
        Assert.Equal(BitConverter.DoubleToInt64Bits(+0.0), BitConverter.DoubleToInt64Bits(szSum.Max));
        Assert.False(szSum.CanPruneRange(0.0, 0.0));
        Assert.True(szSum.CanPruneRange(1.0, 2.0));

        double[] nanBlock = [1.0, 2.0, 3.0, 4.0, BitConverter.UInt64BitsToDouble(0x7FF0000000000001UL), 5.0, 6.0, 7.0];
        var nanSum = AlpZoneMapSummary.ComputeSummary(nanBlock);
        Assert.True(nanSum.HasNaN && nanSum.HasNonFinite);
        Assert.False(nanSum.CanPruneRange(100.0, 200.0));

        lenGen.SelectMany(len => floatGen.Array[len]).Sample(arr =>
        {
            var expected = AlpZoneMapSummary.ComputeSummaryScalar(arr);
            var actual = AlpZoneMapSummary.ComputeSummary(arr);
            return SummariesBitEqual(expected, actual);
        }, iter: 120, seed: "000000000065");

        lenGen.SelectMany(len => doubleGen.Array[len]).Sample(arr =>
        {
            var expected = AlpZoneMapSummary.ComputeSummaryScalar(arr);
            var actual = AlpZoneMapSummary.ComputeSummary(arr);
            return SummariesBitEqual(expected, actual);
        }, iter: 120, seed: "000000000066");
    }

    [Fact]
    public void FastLanesBitUnpacker_AdvSimdAndSve_ValidateArguments()
    {
        var packed64 = new byte[64];
        var packedShort = new byte[2];
        var dst32 = new uint[16];
        var dst32Short = new uint[15];
        var dst64 = new ulong[8];
        var dst64Short = new ulong[7];

        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack16_AdvSimd(packed64, dst32, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack16_AdvSimd(packed64, dst32, 33, 66));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack16_AdvSimd(packed64, dst32Short, 4, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack16_AdvSimd(packed64, dst32, 4, 7));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack16_AdvSimd(packedShort, dst32, 4, 8));

        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack16_Sve(packed64, dst32, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack16_Sve(packed64, dst32, 33, 66));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack16_Sve(packed64, dst32Short, 4, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack16_Sve(packed64, dst32, 4, 7));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack16_Sve(packedShort, dst32, 4, 8));

        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack8_64_AdvSimd(packed64, dst64, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack8_64_AdvSimd(packed64, dst64, 65, 65));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack8_64_AdvSimd(packed64, dst64Short, 8, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack8_64_AdvSimd(packed64, dst64, 8, 7));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack8_64_AdvSimd(packedShort, dst64, 8, 8));

        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack8_64_Sve(packed64, dst64, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack8_64_Sve(packed64, dst64, 65, 65));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack8_64_Sve(packed64, dst64Short, 8, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesBitUnpacker.Unpack8_64_Sve(packed64, dst64, 8, 7));
        Assert.Throws<ArgumentException>(() => FastLanesBitUnpacker.Unpack8_64_Sve(packedShort, dst64, 8, 8));
    }

    private static bool SummariesBitEqual(AlpZoneMapSummary a, AlpZoneMapSummary b)
        => a.HasAnyFinite == b.HasAnyFinite
            && a.HasNaN == b.HasNaN
            && a.HasNonFinite == b.HasNonFinite
            && BitConverter.DoubleToInt64Bits(a.Min) == BitConverter.DoubleToInt64Bits(b.Min)
            && BitConverter.DoubleToInt64Bits(a.Max) == BitConverter.DoubleToInt64Bits(b.Max);
}
