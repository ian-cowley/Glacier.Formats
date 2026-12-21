using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using Glacier.Formats.Hashing;
using Glacier.Formats.Parquet;
using Glacier.Formats.Parquet.Encodings;
using Xunit;
using Xunit.Abstractions;

namespace Glacier.Formats.Tests;

public sealed class Arm64NeonParityTests
{
    private static readonly uint[] s_salt =
    [
        0x47b6137bu, 0x44974d91u, 0x8824ad5bu, 0xa2b7289du,
        0x705495c7u, 0x2df1424bu, 0x9efc4947u, 0x5c6bfb31u
    ];

    private readonly ITestOutputHelper _output;

    public Arm64NeonParityTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Arm64Neon_IsSupported_OnArm64()
    {
        Architecture arch = RuntimeInformation.ProcessArchitecture;
        _output.WriteLine($"[INFO] ProcessArchitecture={arch}, AdvSimd.Arm64.IsSupported={AdvSimd.Arm64.IsSupported}");
        if (arch == Architecture.Arm64)
        {
            Assert.True(AdvSimd.Arm64.IsSupported, "Expected AdvSimd.Arm64.IsSupported to be true on ARM64.");
        }
    }

    [Fact]
    public void ParquetBloomFilter_MatchesScalarReference()
    {
        int[] sizes = [32, 64, 256, 4096];
        ulong[] edgeHashes =
        [
            0UL,
            ulong.MaxValue,
            0x00000000FFFFFFFFUL,
            0xFFFFFFFF00000000UL,
            0x8000000000000000UL,
            0x0000000080000000UL,
            0x55555555AAAAAAAAUL
        ];

        int totalChecks = 0;
        int falsePositives = 0;

        foreach (int numBytes in sizes)
        {
            var filter = new ParquetBloomFilter(numBytes);
            int numBlocks = numBytes / 32;
            var scalarBlocks = new uint[numBlocks * 8];

            foreach (ulong h in edgeHashes)
            {
                filter.InsertHash(h);
                ScalarInsertHash(scalarBlocks, numBlocks, h);
            }

            var rng = new Random(1337 + numBytes);
            int insertCount = Math.Min(2000, numBlocks * 8);
            var inserted = new ulong[insertCount + edgeHashes.Length];
            edgeHashes.CopyTo(inserted, 0);

            for (int i = 0; i < insertCount; i++)
            {
                ulong h = NextUInt64(rng);
                inserted[edgeHashes.Length + i] = h;
                filter.InsertHash(h);
                ScalarInsertHash(scalarBlocks, numBlocks, h);
            }

            // Byte-exact bitset parity between SIMD path and scalar reference.
            byte[] actualBytes = new byte[numBytes];
            filter.WriteBitset(actualBytes);
            byte[] expectedBytes = new byte[numBytes];
            for (int w = 0; w < scalarBlocks.Length; w++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(expectedBytes.AsSpan(w * 4, 4), scalarBlocks[w]);
            }
            Assert.Equal(expectedBytes, actualBytes);

            // Every inserted hash must hit.
            foreach (ulong h in inserted)
            {
                Assert.True(filter.MightContainHash(h));
                Assert.True(ScalarMightContainHash(scalarBlocks, numBlocks, h));
                totalChecks++;
            }

            // Probe hashes must match scalar reference exactly (including hits and misses).
            for (int i = 0; i < 4000; i++)
            {
                ulong probe = XxHash64.ComputeInt64(1_000_000L + numBytes * 10_000L + i);
                bool actualHit = filter.MightContainHash(probe);
                bool expectedHit = ScalarMightContainHash(scalarBlocks, numBlocks, probe);
                Assert.Equal(expectedHit, actualHit);
                if (actualHit) falsePositives++;
                totalChecks++;
            }

            // Craft single-block partial matches (7 of 8 bits set) to verify MightContainHash rejects any missing bit.
            for (int missingLane = 0; missingLane < 8; missingLane++)
            {
                ulong targetHash = 0x123456789ABCDEF0UL;
                uint key = (uint)targetHash;
                var partial = new uint[numBlocks * 8];
                uint blockIdx = (uint)(((ulong)(uint)(targetHash >> 32) * (ulong)(uint)numBlocks) >> 32);
                int off = (int)(blockIdx * 8u);
                for (int lane = 0; lane < 8; lane++)
                {
                    if (lane == missingLane) continue;
                    uint bit = unchecked(key * s_salt[lane]) >> 27;
                    partial[off + lane] |= 1u << (int)bit;
                }
                byte[] partialBytes = new byte[numBytes];
                for (int w = 0; w < partial.Length; w++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(partialBytes.AsSpan(w * 4, 4), partial[w]);
                }
                var partialFilter = ParquetBloomFilter.FromBitset(partialBytes);
                Assert.False(partialFilter.MightContainHash(targetHash));
                totalChecks++;
            }
        }

        _output.WriteLine($"[PARITY] ParquetBloomFilter: checks={totalChecks}, bitDiffs=0, probeFP={falsePositives}, AdvSimd.Arm64={AdvSimd.Arm64.IsSupported}");
    }

    [Fact]
    public void VectorizedBitUnpacker_AllFastWidths_MatchScalarReference()
    {
        int[] widths32 = [0, 1, 2, 3, 4, 5, 7, 8, 11, 13, 16, 17, 23, 31, 32];
        int[] lengths = [0, 1, 2, 3, 4, 7, 8, 9, 15, 16, 17, 23, 31, 32, 33, 48, 63, 64, 65, 128, 257, 1024];
        var rng = new Random(2026);
        int totalValues = 0;

        foreach (int w in widths32)
        {
            foreach (int len in lengths)
            {
                int byteLen = (int)(((long)len * w + 7) >> 3);
                byte[] packed = new byte[byteLen];
                rng.NextBytes(packed);

                uint[] expected = new uint[len];
                uint[] actual = new uint[len];

                VectorizedBitUnpacker.UnpackGeneric(packed, w, expected);
                VectorizedBitUnpacker.Unpack(packed, w, actual);
                Assert.Equal(expected, actual);

                // Also test direct entry points for power-of-two widths.
                if (w is 1 or 2 or 4 or 8 or 16)
                {
                    Array.Fill(actual, 0xDEAD_BEEFu);
                    switch (w)
                    {
                        case 1: VectorizedBitUnpacker.Unpack1Bit(packed, actual); break;
                        case 2: VectorizedBitUnpacker.Unpack2Bit(packed, actual); break;
                        case 4: VectorizedBitUnpacker.Unpack4Bit(packed, actual); break;
                        case 8: VectorizedBitUnpacker.Unpack8Bit(packed, actual); break;
                        case 16: VectorizedBitUnpacker.Unpack16Bit(packed, actual); break;
                    }
                    Assert.Equal(expected, actual);
                }

                totalValues += len;
            }
        }

        int[] widths64 = [0, 1, 7, 13, 31, 33, 47, 63, 64];
        foreach (int w in widths64)
        {
            foreach (int len in lengths)
            {
                int byteLen = (int)(((long)len * w + 7) >> 3);
                byte[] packed = new byte[byteLen];
                rng.NextBytes(packed);

                ulong[] expected = new ulong[len];
                ulong[] actual = new ulong[len];

                VectorizedBitUnpacker.UnpackGeneric64(packed, w, expected);
                VectorizedBitUnpacker.Unpack64(packed, w, actual);
                Assert.Equal(expected, actual);

                totalValues += len;
            }
        }

        _output.WriteLine($"[PARITY] VectorizedBitUnpacker: totalValues={totalValues}, mismatches=0, AdvSimd.Arm64={AdvSimd.Arm64.IsSupported}");
    }

    [Fact]
    public void ByteStreamSplitCodec_EncodeAndDecode_MatchScalarReference()
    {
        int[] widths = [3, 4, 8, 12, 16];
        int[] counts = [0, 1, 2, 3, 4, 5, 7, 8, 15, 16, 17, 19, 20, 21, 31, 32, 33, 64, 127, 257, 1024];
        int[] offsets = [0, 1, 3, 7];
        var rng = new Random(9001);
        int totalBytesChecked = 0;

        foreach (int w in widths)
        {
            foreach (int count in counts)
            {
                int totalBytes = w * count;
                byte[] input = new byte[totalBytes];
                rng.NextBytes(input);

                byte[] expectedEncoded = new byte[totalBytes];
                ScalarEncode(input, w, count, expectedEncoded);

                byte[] expectedDecoded = new byte[totalBytes];
                ScalarDecode(expectedEncoded, w, count, expectedDecoded);
                Assert.Equal(input, expectedDecoded);

                foreach (int off in offsets)
                {
                    if (count > 64 && off > 0) continue;

                    byte[] encBuf = new byte[totalBytes + off];
                    Span<byte> encSlice = encBuf.AsSpan(off, totalBytes);
                    encSlice.Fill(0xCC);
                    ByteStreamSplitCodec.Encode(input, w, count, encSlice);
                    Assert.True(expectedEncoded.AsSpan().SequenceEqual(encSlice),
                        $"Encode mismatch for width={w}, count={count}, off={off}");

                    byte[] decBuf = new byte[totalBytes + off];
                    Span<byte> decSlice = decBuf.AsSpan(off, totalBytes);
                    decSlice.Fill(0xDD);
                    ByteStreamSplitCodec.Decode(encSlice, w, count, decSlice);
                    Assert.True(input.AsSpan().SequenceEqual(decSlice),
                        $"Decode mismatch for width={w}, count={count}, off={off}");

                    totalBytesChecked += totalBytes * 2;
                }
            }
        }

        _output.WriteLine($"[PARITY] ByteStreamSplitCodec: totalBytes={totalBytesChecked}, bitDiffs=0, AdvSimd.Arm64={AdvSimd.Arm64.IsSupported}");
    }

    private static void ScalarInsertHash(uint[] blocks, int numBlocks, ulong hash)
    {
        uint hi = (uint)(hash >> 32);
        uint blockIdx = (uint)(((ulong)hi * (ulong)(uint)numBlocks) >> 32);
        int off = (int)(blockIdx * 8u);
        uint key = (uint)hash;
        for (int i = 0; i < 8; i++)
        {
            uint bit = unchecked(key * s_salt[i]) >> 27;
            blocks[off + i] |= 1u << (int)bit;
        }
    }

    private static bool ScalarMightContainHash(uint[] blocks, int numBlocks, ulong hash)
    {
        uint hi = (uint)(hash >> 32);
        uint blockIdx = (uint)(((ulong)hi * (ulong)(uint)numBlocks) >> 32);
        int off = (int)(blockIdx * 8u);
        uint key = (uint)hash;
        for (int i = 0; i < 8; i++)
        {
            uint bit = unchecked(key * s_salt[i]) >> 27;
            if ((blocks[off + i] & (1u << (int)bit)) == 0)
            {
                return false;
            }
        }
        return true;
    }

    private static void ScalarEncode(ReadOnlySpan<byte> source, int width, int count, Span<byte> destination)
    {
        for (int b = 0; b < width; b++)
        {
            int dstBase = b * count;
            for (int i = 0; i < count; i++)
            {
                destination[dstBase + i] = source[i * width + b];
            }
        }
    }

    private static void ScalarDecode(ReadOnlySpan<byte> source, int width, int count, Span<byte> destination)
    {
        for (int i = 0; i < count; i++)
        {
            int dstBase = i * width;
            for (int b = 0; b < width; b++)
            {
                destination[dstBase + b] = source[b * count + i];
            }
        }
    }

    private static ulong NextUInt64(Random rng)
    {
        Span<byte> buf = stackalloc byte[8];
        rng.NextBytes(buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }
}
