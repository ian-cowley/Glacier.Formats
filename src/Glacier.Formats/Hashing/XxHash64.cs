namespace Glacier.Formats.Hashing;

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// Pure C# zero-allocation XXH64 (xxHash 64-bit) implementation used by Apache Parquet Split Block Bloom Filters.
/// </summary>
public static class XxHash64
{
    private const ulong Prime1 = 11400714785074694791UL;
    private const ulong Prime2 = 14029467366897019727UL;
    private const ulong Prime3 = 1609587929392839161UL;
    private const ulong Prime4 = 9650029242287828579UL;
    private const ulong Prime5 = 2870177450012600261UL;

    /// <summary>
    /// Computes the 64-bit xxHash digest of <paramref name="data"/> using the specified <paramref name="seed"/> (default <c>0</c>).
    /// </summary>
    /// <param name="data">The input byte span.</param>
    /// <param name="seed">Optional 64-bit seed (Parquet Bloom filters use <c>0</c>).</param>
    /// <returns>The 64-bit xxHash digest.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static ulong Compute(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        int len = data.Length;
        ref byte src = ref MemoryMarshal.GetReference(data);
        int offset = 0;
        ulong hash;

        if (len >= 32)
        {
            ulong v1 = unchecked(seed + Prime1 + Prime2);
            ulong v2 = unchecked(seed + Prime2);
            ulong v3 = seed;
            ulong v4 = unchecked(seed - Prime1);

            int limit = len - 32;
            do
            {
                v1 = Round(v1, ReadU64(ref src, offset));
                v2 = Round(v2, ReadU64(ref src, offset + 8));
                v3 = Round(v3, ReadU64(ref src, offset + 16));
                v4 = Round(v4, ReadU64(ref src, offset + 24));
                offset += 32;
            } while (offset <= limit);

            hash = BitOperations.RotateLeft(v1, 1)
                 + BitOperations.RotateLeft(v2, 7)
                 + BitOperations.RotateLeft(v3, 12)
                 + BitOperations.RotateLeft(v4, 18);

            hash = MergeRound(hash, v1);
            hash = MergeRound(hash, v2);
            hash = MergeRound(hash, v3);
            hash = MergeRound(hash, v4);
        }
        else
        {
            hash = unchecked(seed + Prime5);
        }

        hash = unchecked(hash + (ulong)(uint)len);

        while (offset <= len - 8)
        {
            ulong k1 = Round(0, ReadU64(ref src, offset));
            hash ^= k1;
            hash = unchecked(BitOperations.RotateLeft(hash, 27) * Prime1 + Prime4);
            offset += 8;
        }

        if (offset <= len - 4)
        {
            ulong k1 = ReadU32(ref src, offset);
            hash ^= unchecked(k1 * Prime1);
            hash = unchecked(BitOperations.RotateLeft(hash, 23) * Prime2 + Prime3);
            offset += 4;
        }

        while (offset < len)
        {
            hash ^= unchecked((ulong)Unsafe.Add(ref src, offset) * Prime5);
            hash = unchecked(BitOperations.RotateLeft(hash, 11) * Prime1);
            offset++;
        }

        return Avalanche(hash);
    }

    /// <summary>Computes the Parquet canonical XXH64 (seed 0) over a little-endian 32-bit signed integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeInt32(int value, ulong seed = 0)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        return Compute(buf, seed);
    }

    /// <summary>Computes the Parquet canonical XXH64 (seed 0) over a little-endian 64-bit signed integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeInt64(long value, ulong seed = 0)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        return Compute(buf, seed);
    }

    /// <summary>Computes the Parquet canonical XXH64 (seed 0) over a little-endian 32-bit IEEE float.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeFloat(float value, ulong seed = 0)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        return Compute(buf, seed);
    }

    /// <summary>Computes the Parquet canonical XXH64 (seed 0) over a little-endian 64-bit IEEE double.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeDouble(double value, ulong seed = 0)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
        return Compute(buf, seed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadU64(ref byte src, int offset)
    {
        ulong val = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset));
        return BitConverter.IsLittleEndian ? val : BinaryPrimitives.ReverseEndianness(val);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadU32(ref byte src, int offset)
    {
        uint val = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, offset));
        return BitConverter.IsLittleEndian ? val : BinaryPrimitives.ReverseEndianness(val);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Round(ulong acc, ulong input)
    {
        acc = unchecked(acc + input * Prime2);
        acc = BitOperations.RotateLeft(acc, 31);
        return unchecked(acc * Prime1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MergeRound(ulong acc, ulong val)
    {
        val = Round(0, val);
        acc ^= val;
        return unchecked(acc * Prime1 + Prime4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Avalanche(ulong hash)
    {
        hash ^= hash >> 33;
        hash = unchecked(hash * Prime2);
        hash ^= hash >> 29;
        hash = unchecked(hash * Prime3);
        hash ^= hash >> 32;
        return hash;
    }
}
