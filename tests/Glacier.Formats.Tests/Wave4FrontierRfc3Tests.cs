namespace Glacier.Formats.Tests;

using System;
using System.Text;
using Glacier.Formats.Encoding;
using Xunit;

public sealed class Wave4FrontierRfc3Tests
{
    [Fact]
    public void FastLanesTransposed1024_AllBitWidths0To32_SimdMatchesScalarExact()
    {
        var rng = new Random(1337);
        uint[] src = new uint[FastLanesTransposed1024.BlockSize];
        uint[] unpackedSimd = new uint[FastLanesTransposed1024.BlockSize];
        uint[] unpackedScalar = new uint[FastLanesTransposed1024.BlockSize];
        byte[] packed = new byte[FastLanesTransposed1024.GetPackedByteLength(32)];

        for (int bw = 0; bw <= 32; bw++)
        {
            uint mask = bw == 32 ? uint.MaxValue : (bw == 0 ? 0u : (1u << bw) - 1u);
            for (int i = 0; i < src.Length; i++)
            {
                // Mix prime multipliers and full-range bit patterns
                uint raw = unchecked((uint)rng.Next() ^ (uint)(i * 2654435761u));
                src[i] = raw & mask;
            }

            int packedLen = FastLanesTransposed1024.GetPackedByteLength(bw);
            Span<byte> slice = packed.AsSpan(0, packedLen);
            FastLanesTransposed1024.Pack1024(src, slice, bw);
            FastLanesTransposed1024.Unpack1024(slice, unpackedSimd, bw);
            FastLanesTransposed1024.Unpack1024Scalar(slice, unpackedScalar, bw);

            Assert.Equal(src, unpackedSimd);
            Assert.Equal(src, unpackedScalar);
        }
    }

    [Fact]
    public void FastLanesTransposed1024_ValidatesBitWidthAndBufferLengths()
    {
        uint[] ok = new uint[FastLanesTransposed1024.BlockSize];
        byte[] tooShort = new byte[8];
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesTransposed1024.GetPackedByteLength(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanesTransposed1024.GetPackedByteLength(33));
        Assert.Throws<ArgumentException>(() => FastLanesTransposed1024.Pack1024(ok, tooShort, 8));
        Assert.Throws<ArgumentException>(() => FastLanesTransposed1024.Unpack1024(tooShort, ok, 8));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(61)]
    [InlineData(127)]
    public void FsstCodec_RoundTripAndCompressedDomainOps_MatchExact(int len)
    {
        var samples = new[]
        {
            Encoding.UTF8.GetBytes("https://glacier.example.com/api/v2/telemetry/stream"),
            Encoding.UTF8.GetBytes("https://glacier.example.com/api/v2/parquet/ingest"),
            Encoding.UTF8.GetBytes("https://glacier.example.com/api/v2/arrow/batch")
        };
        var codec = FsstCodec.Train(samples);

        byte[] input = new byte[len];
        var rng = new Random(len + 17);
        for (int i = 0; i < len; i++)
        {
            input[i] = (i % 3 == 0) ? (byte)'a' : (byte)rng.Next(0, 256);
        }

        byte[] compressed = codec.Compress(input);
        byte[] restored = new byte[len];
        int decodedLen = codec.Decompress(compressed, restored);
        Assert.Equal(len, decodedLen);
        Assert.Equal(input, restored);

        Assert.True(codec.EqualsCompressed(compressed, input));
        if (len > 0)
        {
            byte[] wrong = (byte[])input.Clone();
            wrong[^1] ^= 0x01;
            Assert.False(codec.EqualsCompressed(compressed, wrong));

            int prefixLen = Math.Max(1, len / 2);
            Assert.True(codec.StartsWithCompressed(compressed, input.AsSpan(0, prefixLen)));
            byte[] badPrefix = input.AsSpan(0, prefixLen).ToArray();
            badPrefix[0] ^= 0xFF;
            Assert.False(codec.StartsWithCompressed(compressed, badPrefix));
        }
    }

    [Fact]
    public void FsstCodec_RepeatedUrls_AchievesCompressionAndPrefixScan()
    {
        var samples = new[]
        {
            Encoding.UTF8.GetBytes("https://glacier.example.com/api/v2/metrics/cpu_usage"),
            Encoding.UTF8.GetBytes("https://glacier.example.com/api/v2/metrics/mem_usage"),
            Encoding.UTF8.GetBytes("https://glacier.example.com/api/v2/metrics/net_bytes")
        };
        var codec = FsstCodec.Train(samples);
        byte[] c0 = codec.Compress(samples[0]);
        Assert.True(c0.Length < samples[0].Length);
        Assert.True(codec.StartsWithCompressed(c0, "https://glacier.example.com/"u8));
        Assert.False(codec.StartsWithCompressed(c0, "http://evil.example.com/"u8));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(33)]
    public void AlpZoneMapSummary_PrimeLengths_AndNonFiniteFlags(int count)
    {
        double[] allNaN = new double[count];
        Array.Fill(allNaN, double.NaN);
        var nanSummary = AlpZoneMapSummary.ComputeSummary(allNaN);
        Assert.False(nanSummary.HasAnyFinite);
        Assert.True(nanSummary.HasNaN);
        Assert.True(nanSummary.HasNonFinite);
        Assert.False(nanSummary.CanPruneRange(0.0, 10.0));

        float[] mixed = new float[count];
        for (int i = 0; i < count; i++) mixed[i] = i;
        mixed[count - 1] = float.PositiveInfinity;
        var mixedSummary = AlpZoneMapSummary.ComputeSummary(mixed);
        Assert.Equal(count > 1, mixedSummary.HasAnyFinite);
        Assert.False(mixedSummary.HasNaN);
        Assert.True(mixedSummary.HasNonFinite);
        Assert.False(mixedSummary.CanPruneRange(1000.0, 2000.0));

        double[] finite = new double[count];
        for (int i = 0; i < count; i++) finite[i] = i + 1.0;
        if (count >= 2) { finite[0] = -0.0; finite[1] = +0.0; }
        var finiteSummary = AlpZoneMapSummary.ComputeSummary(finite);
        Assert.True(finiteSummary.HasAnyFinite);
        Assert.False(finiteSummary.HasNonFinite);
        Assert.True(finiteSummary.CanPruneRange(1000.0, 2000.0));
        if (count >= 2) Assert.True(double.IsNegative(finiteSummary.Min));
    }
}
