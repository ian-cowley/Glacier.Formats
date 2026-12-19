namespace Glacier.Formats.Tests;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using CsCheck;
using Glacier.Formats.Arrow;
using Glacier.Formats.Encoding;
using Glacier.Formats.Parquet;
using Xunit;

/// <summary>
/// Deterministic CsCheck property-based SIMD == scalar equivalence and codec round-trip shrinking suite
/// (Phase 2 verification for FastLanes, FLMM1024, ALP/ALP-RD, FSST, Arrow IPC, and Parquet).
/// </summary>
public sealed class CsCheckSimdAndCodecPropertyTests
{
    private static readonly int[] PrimeAndBoundaryLengths =
        [0, 1, 2, 3, 7, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 257, 1021, 1024, 1025];

    private static readonly int[] ShortPrimeLengths = [0, 1, 2, 3, 7, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 257];

    private static readonly Gen<double> PathologicalDoubleGen = Gen.Frequency(
        (6, Gen.Double[-1e6, 1e6]),
        (2, Gen.Select(Gen.Int[-100_000, 100_000], Gen.Int[0, 6]).Select((m, e) => m * Math.Pow(10.0, -e))),
        (2, Gen.OneOf(
            0.0,
            -0.0,
            double.Epsilon,
            -double.Epsilon,
            double.PositiveInfinity,
            double.NegativeInfinity,
            double.NaN,
            BitConverter.UInt64BitsToDouble(0x7FF8_0000_0000_1234UL), // payload quiet NaN
            BitConverter.UInt64BitsToDouble(0xFFF8_0000_0000_5678UL)  // negative payload NaN
        ))
    );

    private static readonly Gen<float> PathologicalFloatGen = Gen.Frequency(
        (6, Gen.Float[-1e4f, 1e4f]),
        (2, Gen.Select(Gen.Int[-10_000, 10_000], Gen.Int[0, 4]).Select((m, e) => (float)(m * Math.Pow(10.0, -e)))),
        (2, Gen.OneOf(
            0.0f,
            -0.0f,
            float.Epsilon,
            -float.Epsilon,
            float.PositiveInfinity,
            float.NegativeInfinity,
            float.NaN,
            BitConverter.UInt32BitsToSingle(0x7FC0_1234u),
            BitConverter.UInt32BitsToSingle(0xFFC0_5678u)
        ))
    );

    private static uint ExtractBitsScalar32(ReadOnlySpan<byte> packed, int bitOffset, int bitWidth)
    {
        uint val = 0;
        for (int b = 0; b < bitWidth; b++)
        {
            int pos = bitOffset + b;
            uint bit = (uint)((packed[pos >> 3] >> (pos & 7)) & 1);
            val |= bit << b;
        }
        return val;
    }

    private static ulong ExtractBitsScalar64(ReadOnlySpan<byte> packed, int bitOffset, int bitWidth)
    {
        ulong val = 0;
        for (int b = 0; b < bitWidth; b++)
        {
            int pos = bitOffset + b;
            ulong bit = (ulong)((packed[pos >> 3] >> (pos & 7)) & 1);
            val |= bit << b;
        }
        return val;
    }

    [Fact]
    public void FastLanesBitUnpacker_Unpack16_SimdMatchesScalarAcrossAllBitWidths()
    {
        var gen = Gen.Select(
            Gen.Int[1, 32],
            Gen.Int[0, 17],
            Gen.Byte.Array[140]);

        gen.Sample((bitWidth, laneOffset, packed) =>
        {
            int requiredBytes = (16 * bitWidth + 7) >> 3;
            Span<uint> scalar = stackalloc uint[16];
            Span<uint> dispatched = stackalloc uint[16];
            Span<uint> avx2 = stackalloc uint[16];
            Span<uint> avx512 = stackalloc uint[16];

            FastLanesBitUnpacker.Unpack16_Scalar(packed, scalar, bitWidth);
            FastLanesBitUnpacker.Unpack16(packed, dispatched, bitWidth);
            FastLanesBitUnpacker.Unpack16_Vector256(packed, avx2, bitWidth, requiredBytes);
            FastLanesBitUnpacker.Unpack16_Vector512(packed, avx512, bitWidth, requiredBytes);

            // Also verify exact-length short buffer (< 64B stackalloc padding paths).
            Span<uint> shortSimd = stackalloc uint[16];
            FastLanesBitUnpacker.Unpack16(packed.AsSpan(0, requiredBytes), shortSimd, bitWidth);

            for (int i = 0; i < 16; i++)
            {
                uint oracle = ExtractBitsScalar32(packed, i * bitWidth, bitWidth);
                Assert.Equal(oracle, scalar[i]);
                Assert.Equal(oracle, dispatched[i]);
                Assert.Equal(oracle, avx2[i]);
                Assert.Equal(oracle, avx512[i]);
                Assert.Equal(oracle, shortSimd[i]);
            }

            Span<uint> offsetOut = stackalloc uint[16];
            FastLanesBitUnpacker.Default.Unpack16Lanes(packed, offsetOut, bitWidth, laneOffset);
            for (int i = 0; i < 16; i++)
            {
                uint oracle = ExtractBitsScalar32(packed, (laneOffset + i) * bitWidth, bitWidth);
                Assert.Equal(oracle, offsetOut[i]);
            }
        }, seed: "000000000001", iter: 250);
    }

    [Fact]
    public void FastLanesBitUnpacker_Unpack8Lanes64_SimdMatchesScalarAcrossAllBitWidths()
    {
        var gen = Gen.Select(
            Gen.Int[1, 64],
            Gen.Byte.Array[72]);

        gen.Sample((bitWidth, packed) =>
        {
            int requiredBytes = (8 * bitWidth + 7) >> 3;
            Span<ulong> scalar = stackalloc ulong[8];
            Span<ulong> dispatched = stackalloc ulong[8];
            Span<ulong> avx2 = stackalloc ulong[8];
            Span<ulong> avx512 = stackalloc ulong[8];

            FastLanesBitUnpacker.Unpack8_64_Scalar(packed, scalar, bitWidth);
            FastLanesBitUnpacker.Unpack8Lanes64(packed, dispatched, bitWidth);
            FastLanesBitUnpacker.Unpack8_64_Vector256(packed, avx2, bitWidth, requiredBytes);
            FastLanesBitUnpacker.Unpack8_64_Vector512(packed, avx512, bitWidth, requiredBytes);

            for (int i = 0; i < 8; i++)
            {
                ulong oracle = ExtractBitsScalar64(packed, i * bitWidth, bitWidth);
                Assert.Equal(oracle, scalar[i]);
                Assert.Equal(oracle, dispatched[i]);
                Assert.Equal(oracle, avx2[i]);
                Assert.Equal(oracle, avx512[i]);
            }
        }, seed: "000000000002", iter: 250);
    }

    [Fact]
    public void FastLanesTransposed1024_PackAndSimdUnpack_MatchesScalarAndTransposeInvolution()
    {
        var gen = Gen.Select(
            Gen.Int[0, 32],
            Gen.UInt.Array[FastLanesTransposed1024.BlockSize]);

        gen.Sample((bitWidth, values) =>
        {
            uint[] transposed = new uint[FastLanesTransposed1024.BlockSize];
            uint[] roundTripped = new uint[FastLanesTransposed1024.BlockSize];
            FastLanesTransposed1024.Transpose(values, transposed);
            FastLanesTransposed1024.Untranspose(transposed, roundTripped);
            Assert.Equal(values, roundTripped);

            byte[] packed = new byte[FastLanesTransposed1024.GetPackedByteLength(bitWidth)];
            FastLanesTransposed1024.Pack1024(values, packed, bitWidth);

            uint[] simdOut = new uint[FastLanesTransposed1024.BlockSize];
            uint[] scalarOut = new uint[FastLanesTransposed1024.BlockSize];
            FastLanesTransposed1024.Unpack1024(packed, simdOut, bitWidth);
            FastLanesTransposed1024.Unpack1024Scalar(packed, scalarOut, bitWidth);

            uint mask = bitWidth == 32 ? uint.MaxValue : (bitWidth == 0 ? 0u : (1u << bitWidth) - 1u);
            for (int i = 0; i < FastLanesTransposed1024.BlockSize; i++)
            {
                uint expected = values[i] & mask;
                Assert.Equal(expected, simdOut[i]);
                Assert.Equal(expected, scalarOut[i]);
            }
        }, seed: "000000000003", iter: 120);
    }

    [Fact]
    public void AlpCodec_DoubleAndFloat_BitExactRoundTripAndZoneMapSoundness()
    {
        var doubleGen = Gen.OneOf(PrimeAndBoundaryLengths)
            .SelectMany(len => PathologicalDoubleGen.Array[len]);

        doubleGen.Sample(values =>
        {
            byte[] buf = new byte[AlpCodec.GetMaxCompressedByteCountDoubles(values.Length)];
            int written = AlpCodec.CompressDoubles(values, buf);
            ReadOnlySpan<byte> slice = buf.AsSpan(0, written);

            Assert.Equal(values.Length, AlpCodec.ReadElementCount(slice));
            AlpZoneMapSummary zm = AlpCodec.ReadZoneMap(slice);
            bool anyNaN = false;
            foreach (double v in values)
            {
                if (double.IsNaN(v)) anyNaN = true;
                else if (values.Length > 0) Assert.False(zm.CanPruneRange(v, v));
            }
            Assert.Equal(anyNaN, zm.HasNaN);

            double[] decSimd = new double[values.Length];
            double[] decScalar = new double[values.Length];
            Assert.Equal(values.Length, AlpCodec.DecompressDoubles(slice, decSimd));
            Assert.Equal(values.Length, AlpCodec.DecompressDoublesScalar(slice, decScalar));

            for (int i = 0; i < values.Length; i++)
            {
                ulong e = BitConverter.DoubleToUInt64Bits(values[i]);
                Assert.Equal(e, BitConverter.DoubleToUInt64Bits(decSimd[i]));
                Assert.Equal(e, BitConverter.DoubleToUInt64Bits(decScalar[i]));
            }
        }, seed: "000000000004", iter: 150);

        var floatGen = Gen.OneOf(PrimeAndBoundaryLengths)
            .SelectMany(len => PathologicalFloatGen.Array[len]);

        floatGen.Sample(values =>
        {
            byte[] buf = new byte[AlpCodec.GetMaxCompressedByteCountFloats(values.Length)];
            int written = AlpCodec.CompressFloats(values, buf);
            ReadOnlySpan<byte> slice = buf.AsSpan(0, written);

            Assert.Equal(values.Length, AlpCodec.ReadElementCount(slice));
            AlpZoneMapSummary zm = AlpCodec.ReadZoneMap(slice);
            bool anyNaN = false;
            foreach (float v in values)
            {
                if (float.IsNaN(v)) anyNaN = true;
                else if (values.Length > 0) Assert.False(zm.CanPruneRange(v, v));
            }
            Assert.Equal(anyNaN, zm.HasNaN);

            float[] decSimd = new float[values.Length];
            float[] decScalar = new float[values.Length];
            Assert.Equal(values.Length, AlpCodec.DecompressFloats(slice, decSimd));
            Assert.Equal(values.Length, AlpCodec.DecompressFloatsScalar(slice, decScalar));

            for (int i = 0; i < values.Length; i++)
            {
                uint e = BitConverter.SingleToUInt32Bits(values[i]);
                Assert.Equal(e, BitConverter.SingleToUInt32Bits(decSimd[i]));
                Assert.Equal(e, BitConverter.SingleToUInt32Bits(decScalar[i]));
            }
        }, seed: "000000000005", iter: 150);
    }

    [Fact]
    public void FsstCodec_RoundTripAndCompressedDomainPredicates_MatchRawBytes()
    {
        Gen<byte> byteWithEscape = Gen.Frequency(
            (4, Gen.Byte[(byte)'a', (byte)'f']),
            (2, Gen.Byte),
            (1, Gen.Const(FsstCodec.EscapeCode)));

        Gen<byte[]> itemGen = Gen.OneOf([0, 1, 2, 3, 7, 15, 16, 17, 31, 33, 63, 65, 127, 257])
            .SelectMany(len => byteWithEscape.Array[len]);

        var listGen = Gen.Select(
            itemGen.Array[1, 16],
            itemGen);

        listGen.Sample((samples, probe) =>
        {
            FsstCodec codec = FsstCodec.Train(samples);
            foreach (byte[] s in samples)
            {
                byte[] comp = codec.Compress(s);
                byte[] dec = new byte[s.Length];
                Assert.Equal(s.Length, codec.Decompress(comp, dec));
                Assert.Equal(s, dec);

                Assert.Equal(s.AsSpan().SequenceEqual(probe), codec.EqualsCompressed(comp, probe));
                Assert.Equal(s.AsSpan().StartsWith(probe), codec.StartsWithCompressed(comp, probe));

                if (s.Length > 0)
                {
                    ReadOnlySpan<byte> prefix = s.AsSpan(0, Math.Max(1, s.Length / 2));
                    Assert.True(codec.StartsWithCompressed(comp, prefix));
                    Assert.True(codec.EqualsCompressed(comp, s));
                }
            }

            // Also round-trip unseen probe bytes (exercises escape-code fallback heavily).
            byte[] compProbe = codec.Compress(probe);
            byte[] decProbe = new byte[probe.Length];
            Assert.Equal(probe.Length, codec.Decompress(compProbe, decProbe));
            Assert.Equal(probe, decProbe);
        }, seed: "000000000006", iter: 120);
    }

    [Fact]
    public void ArrowIpc_And_Parquet_RoundTripPreservesColumnsAndNulls()
    {
        var rowGen = Gen.OneOf(ShortPrimeLengths).SelectMany(len =>
            Gen.Select(
                Gen.OneOf(int.MinValue, -1, 0, 1, int.MaxValue).Array[len],
                Gen.Bool.Array[len],
                Gen.OneOf(0.0, -0.0, 1.25, -42.5, double.PositiveInfinity, double.NegativeInfinity).Array[len],
                Gen.OneOf("", "a", "hello", "東京", "😀_utf8_long_string").Array[len]));

        rowGen.Sample((ints, valids, doubles, strs) =>
        {
            int n = ints.Length;
            var schema = new ArrowSchema(
            [
                new ArrowField("i", ArrowType.Int32, isNullable: true),
                new ArrowField("d", ArrowType.Double, isNullable: true),
                new ArrowField("s", ArrowType.Utf8, isNullable: true)
            ]);

            int nullCount = 0;
            int bitmapLen = (n + 7) >> 3;
            byte[] bitmap = new byte[bitmapLen];
            for (int i = 0; i < n; i++)
            {
                if (valids[i]) bitmap[i >> 3] |= (byte)(1 << (i & 7));
                else nullCount++;
            }

            byte[] iBytes = MemoryMarshal.AsBytes(ints.AsSpan()).ToArray();
            byte[] dBytes = MemoryMarshal.AsBytes(doubles.AsSpan()).ToArray();

            int[] offsets = new int[n + 1];
            int totalUtf8 = 0;
            for (int i = 0; i < n; i++)
            {
                offsets[i] = totalUtf8;
                totalUtf8 += valids[i] ? Encoding.UTF8.GetByteCount(strs[i]) : 0;
            }
            offsets[n] = totalUtf8;
            byte[] strData = new byte[totalUtf8];
            int pos = 0;
            for (int i = 0; i < n; i++)
            {
                if (!valids[i]) continue;
                pos += Encoding.UTF8.GetBytes(strs[i], strData.AsSpan(pos));
            }
            byte[] offBytes = MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray();

            var batch = new ArrowRecordBatch(schema, n,
            [
                new ArrowColumn(schema.GetField(0), n, nullCount, bitmap, ReadOnlyMemory<byte>.Empty, iBytes),
                new ArrowColumn(schema.GetField(1), n, nullCount, bitmap, ReadOnlyMemory<byte>.Empty, dBytes),
                new ArrowColumn(schema.GetField(2), n, nullCount, bitmap, offBytes, strData)
            ]);

            // Arrow IPC round-trip
            var bw = new ArrayBufferWriter<byte>();
            ArrowStreamWriter.WriteSchema(bw, schema);
            ArrowStreamWriter.WriteRecordBatch(bw, batch);
            ArrowStreamWriter.WriteEndOfStream(bw);
            ReadOnlyMemory<byte> ipcMem = bw.WrittenMemory;
            ArrowSchema rSchema = ArrowStreamReader.ReadSchema(ipcMem.Span, out int consumed);
            ArrowRecordBatch? rBatch = ArrowStreamReader.ReadRecordBatch(ipcMem.Slice(consumed), rSchema, out _);
            Assert.NotNull(rBatch);
            Assert.Equal(n, rBatch.RowCount);
            for (int i = 0; i < n; i++)
            {
                Assert.Equal(valids[i], !rBatch.Column(0).IsNull(i));
                if (valids[i])
                {
                    Assert.Equal(ints[i], MemoryMarshal.Cast<byte, int>(rBatch.Column(0).DataBuffer.Span)[i]);
                    Assert.Equal(BitConverter.DoubleToUInt64Bits(doubles[i]), BitConverter.DoubleToUInt64Bits(MemoryMarshal.Cast<byte, double>(rBatch.Column(1).DataBuffer.Span)[i]));
                    Assert.Equal(strs[i], rBatch.Column(2).GetString(i));
                }
            }

            // Parquet round-trip (for non-empty row counts)
            if (n > 0)
            {
                byte[] parquet = ParquetWriter.WriteToBytes(batch, CompressionCodec.Uncompressed);
                ArrowRecordBatch pqBatch = ParquetReader.ReadBytes(parquet);
                Assert.Equal(n, pqBatch.RowCount);
                for (int i = 0; i < n; i++)
                {
                    Assert.Equal(valids[i], !pqBatch.Column(0).IsNull(i));
                    if (valids[i])
                    {
                        Assert.Equal(ints[i], MemoryMarshal.Cast<byte, int>(pqBatch.Column(0).DataBuffer.Span)[i]);
                        Assert.Equal(BitConverter.DoubleToUInt64Bits(doubles[i]), BitConverter.DoubleToUInt64Bits(MemoryMarshal.Cast<byte, double>(pqBatch.Column(1).DataBuffer.Span)[i]));
                        Assert.Equal(strs[i], pqBatch.Column(2).GetString(i));
                    }
                }
            }
        }, seed: "000000000007", iter: 80);
    }
}
