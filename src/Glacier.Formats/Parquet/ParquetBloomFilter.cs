namespace Glacier.Formats.Parquet;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Glacier.Formats.Hashing;

/// <summary>
/// Apache Parquet Split Block Bloom Filter (SBBF) using 256-bit (8 x uint32) blocks and canonical XXH64 hashing.
/// Supports AVX2 and ARM64 NEON (AdvSimd) vectorized bit testing and insertion with scalar fallback.
/// </summary>
public sealed class ParquetBloomFilter
{
    private const int BytesPerBlock = 32;
    private const int MinimumBytes = 32;
    private const int MaximumBytes = 128 * 1024 * 1024;

    private static ReadOnlySpan<uint> Salt =>
    [
        0x47b6137bu,
        0x44974d91u,
        0x8824ad5bu,
        0xa2b7289du,
        0x705495c7u,
        0x2df1424bu,
        0x9efc4947u,
        0x5c6bfb31u
    ];

    private static readonly Vector256<uint> s_saltVec = Vector256.Create(
        0x47b6137bu, 0x44974d91u, 0x8824ad5bu, 0xa2b7289du,
        0x705495c7u, 0x2df1424bu, 0x9efc4947u, 0x5c6bfb31u);

    private static readonly Vector128<uint> s_saltVecLo = Vector128.Create(
        0x47b6137bu, 0x44974d91u, 0x8824ad5bu, 0xa2b7289du);

    private static readonly Vector128<uint> s_saltVecHi = Vector128.Create(
        0x705495c7u, 0x2df1424bu, 0x9efc4947u, 0x5c6bfb31u);

    private readonly uint[] _blocks;
    private readonly int _numBlocks;

    /// <summary>Gets the size of the Bloom filter bitset in bytes.</summary>
    public int NumBytes => _numBlocks * BytesPerBlock;

    /// <summary>
    /// Initializes a new <see cref="ParquetBloomFilter"/> sized to hold <paramref name="numBytes"/> bytes
    /// (rounded up to a power-of-2 multiple of 32 bytes, minimum 32 bytes).
    /// </summary>
    public ParquetBloomFilter(int numBytes)
    {
        if (numBytes < 0 || numBytes > MaximumBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(numBytes), $"Bloom filter size must be between 0 and {MaximumBytes} bytes.");
        }

        int normalized = Math.Max(MinimumBytes, numBytes);
        int pow2 = 32;
        while (pow2 < normalized && pow2 < MaximumBytes)
        {
            pow2 <<= 1;
        }

        _numBlocks = pow2 / BytesPerBlock;
        _blocks = new uint[_numBlocks * 8];
    }

    private ParquetBloomFilter(uint[] blocks, int numBlocks)
    {
        _blocks = blocks;
        _numBlocks = numBlocks;
    }

    /// <summary>
    /// Computes the optimal power-of-2 Bloom filter byte size for <paramref name="ndv"/> distinct values
    /// and target false positive probability <paramref name="fpp"/>.
    /// </summary>
    public static int OptimalNumBytes(long ndv, double fpp = 0.01)
    {
        if (ndv <= 0) return MinimumBytes;
        if (fpp <= 0.0 || fpp >= 1.0) throw new ArgumentOutOfRangeException(nameof(fpp));

        // Parquet spec formula: m = -8 * ndv / ln(1 - fpp^(1/8))
        double m = -8.0 * ndv / Math.Log(1.0 - Math.Pow(fpp, 1.0 / 8.0));
        long bytes = Math.Max(MinimumBytes, ((long)Math.Ceiling(m / 8.0) + 31L) & ~31L);
        long pow2 = MinimumBytes;
        while (pow2 < bytes && pow2 < MaximumBytes)
        {
            pow2 <<= 1;
        }
        return (int)Math.Min(pow2, MaximumBytes);
    }

    /// <summary>Inserts a pre-computed XXH64 hash into the filter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void InsertHash(ulong hash)
    {
        int wordOffset = GetBlockWordOffset(hash);
        uint key = (uint)hash;

        if (Avx2.IsSupported)
        {
            ref uint blockRef = ref _blocks[wordOffset];
            Vector256<uint> blockVec = Vector256.LoadUnsafe(ref blockRef);
            Vector256<uint> maskVec = ComputeMaskVector(key);
            Vector256.BitwiseOr(blockVec, maskVec).StoreUnsafe(ref blockRef);
            return;
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            ref uint blockRef = ref _blocks[wordOffset];
            Vector128<uint> keyVec = Vector128.Create(key);
            Vector128<uint> bLo = Vector128.LoadUnsafe(ref blockRef);
            Vector128<uint> bHi = Vector128.LoadUnsafe(ref blockRef, 4);
            Vector128<uint> mLo = ComputeMaskVector128(keyVec, s_saltVecLo);
            Vector128<uint> mHi = ComputeMaskVector128(keyVec, s_saltVecHi);
            AdvSimd.Or(bLo, mLo).StoreUnsafe(ref blockRef);
            AdvSimd.Or(bHi, mHi).StoreUnsafe(ref blockRef, 4);
            return;
        }

        for (int i = 0; i < 8; i++)
        {
            uint bit = unchecked(key * Salt[i]) >> 27;
            _blocks[wordOffset + i] |= 1u << (int)bit;
        }
    }

    /// <summary>Checks whether a pre-computed XXH64 hash might be present in the filter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MightContainHash(ulong hash)
    {
        int wordOffset = GetBlockWordOffset(hash);
        uint key = (uint)hash;

        if (Avx2.IsSupported)
        {
            Vector256<uint> blockVec = Vector256.LoadUnsafe(ref _blocks[wordOffset]);
            Vector256<uint> maskVec = ComputeMaskVector(key);
            return Avx.TestC(blockVec, maskVec);
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            ref uint blockRef = ref _blocks[wordOffset];
            Vector128<uint> keyVec = Vector128.Create(key);
            Vector128<uint> bLo = Vector128.LoadUnsafe(ref blockRef);
            Vector128<uint> bHi = Vector128.LoadUnsafe(ref blockRef, 4);
            Vector128<uint> mLo = ComputeMaskVector128(keyVec, s_saltVecLo);
            Vector128<uint> mHi = ComputeMaskVector128(keyVec, s_saltVecHi);
            Vector128<uint> missing = AdvSimd.Or(
                AdvSimd.BitwiseClear(mLo, bLo),
                AdvSimd.BitwiseClear(mHi, bHi));
            return AdvSimd.Arm64.MaxAcross(missing).ToScalar() == 0u;
        }

        for (int i = 0; i < 8; i++)
        {
            uint bit = unchecked(key * Salt[i]) >> 27;
            if ((_blocks[wordOffset + i] & (1u << (int)bit)) == 0)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Inserts a raw PLAIN-encoded value span.</summary>
    public void Insert(ReadOnlySpan<byte> value) => InsertHash(XxHash64.Compute(value));

    /// <summary>Inserts a 32-bit signed integer.</summary>
    public void InsertInt32(int value) => InsertHash(XxHash64.ComputeInt32(value));

    /// <summary>Inserts a 64-bit signed integer.</summary>
    public void InsertInt64(long value) => InsertHash(XxHash64.ComputeInt64(value));

    /// <summary>Inserts a 32-bit IEEE float.</summary>
    public void InsertFloat(float value) => InsertHash(XxHash64.ComputeFloat(value));

    /// <summary>Inserts a 64-bit IEEE double.</summary>
    public void InsertDouble(double value) => InsertHash(XxHash64.ComputeDouble(value));

    /// <summary>Checks whether a raw PLAIN-encoded value span might exist in the filter.</summary>
    public bool MightContain(ReadOnlySpan<byte> value) => MightContainHash(XxHash64.Compute(value));

    /// <summary>Checks whether a 32-bit signed integer might exist in the filter.</summary>
    public bool MightContainInt32(int value) => MightContainHash(XxHash64.ComputeInt32(value));

    /// <summary>Checks whether a 64-bit signed integer might exist in the filter.</summary>
    public bool MightContainInt64(long value) => MightContainHash(XxHash64.ComputeInt64(value));

    /// <summary>Checks whether a 32-bit IEEE float might exist in the filter.</summary>
    public bool MightContainFloat(float value) => MightContainHash(XxHash64.ComputeFloat(value));

    /// <summary>Checks whether a 64-bit IEEE double might exist in the filter.</summary>
    public bool MightContainDouble(double value) => MightContainHash(XxHash64.ComputeDouble(value));

    /// <summary>Copies the raw little-endian bitset into <paramref name="destination"/>.</summary>
    public void WriteBitset(Span<byte> destination)
    {
        if (destination.Length < NumBytes)
        {
            throw new ArgumentException($"Destination span must be at least {NumBytes} bytes.", nameof(destination));
        }

        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(_blocks.AsSpan()).CopyTo(destination);
        }
        else
        {
            for (int i = 0; i < _blocks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(i * 4, 4), _blocks[i]);
            }
        }
    }

    /// <summary>Creates a <see cref="ParquetBloomFilter"/> from a raw Parquet Bloom filter bitset.</summary>
    public static ParquetBloomFilter FromBitset(ReadOnlySpan<byte> bitset)
    {
        if (bitset.Length < MinimumBytes || (bitset.Length & 31) != 0)
        {
            throw new InvalidDataException($"Invalid Parquet Bloom filter bitset length {bitset.Length}. Must be a positive multiple of 32.");
        }

        int numBlocks = bitset.Length / BytesPerBlock;
        uint[] blocks = new uint[numBlocks * 8];
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.Cast<byte, uint>(bitset).CopyTo(blocks);
        }
        else
        {
            for (int i = 0; i < blocks.Length; i++)
            {
                blocks[i] = BinaryPrimitives.ReadUInt32LittleEndian(bitset.Slice(i * 4, 4));
            }
        }

        return new ParquetBloomFilter(blocks, numBlocks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetBlockWordOffset(ulong hash)
    {
        uint hi = (uint)(hash >> 32);
        uint blockIdx = (uint)(((ulong)hi * (ulong)(uint)_numBlocks) >> 32);
        return (int)(blockIdx * 8u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> ComputeMaskVector(uint key)
    {
        Vector256<uint> keyVec = Vector256.Create(key);
        Vector256<uint> prod = Avx2.MultiplyLow(keyVec, s_saltVec);
        Vector256<uint> shifts = Avx2.ShiftRightLogical(prod, 27);
        return Avx2.ShiftLeftLogicalVariable(Vector256<uint>.One, shifts);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> ComputeMaskVector128(Vector128<uint> keyVec, Vector128<uint> saltVec)
    {
        Vector128<uint> prod = AdvSimd.Multiply(keyVec, saltVec);
        Vector128<uint> shifts = AdvSimd.ShiftRightLogical(prod, 27);
        return AdvSimd.ShiftLogical(Vector128<uint>.One, shifts.AsInt32());
    }
}
