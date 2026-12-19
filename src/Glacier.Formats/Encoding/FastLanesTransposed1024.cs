namespace Glacier.Formats.Encoding;

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

#pragma warning disable SYSLIB5003

/// <summary>
/// True transposed 1024-lane FastLanes (FLMM1024) bit-packing and unpacking engine for 32-bit unsigned integers.
/// Uses the interleaved 1024-value layout (32 vertical lanes x 32 sequential rows per lane) with hardware-accelerated
/// <see cref="Vector512"/>, <see cref="Vector256"/>, <see cref="Vector128"/> (including ARM64 AdvSimd), and scalar fallback.
/// </summary>
public static class FastLanesTransposed1024
{
    /// <summary>Number of 32-bit elements in a single FastLanes block.</summary>
    public const int BlockSize = 1024;

    /// <summary>Number of vertical 32-bit lanes in an FLMM1024 block.</summary>
    public const int LaneCount = 32;

    /// <summary>Number of packed rows per lane in an FLMM1024 block.</summary>
    public const int RowsPerLane = 32;

    /// <summary>Exact FastLanes base-8 permutation order inside each 8-element mini-group.</summary>
    private static readonly int[] Order8 = [0, 4, 2, 6, 1, 5, 3, 7];

    /// <summary>Precomputed FLMM1024 permutation mapping logical index [0..1023] to transposed slot [0..1023].</summary>
    private static readonly ushort[] LogicalToTransposed = BuildLogicalToTransposed();

    /// <summary>Precomputed inverse permutation mapping transposed slot [0..1023] back to logical index [0..1023].</summary>
    private static readonly ushort[] TransposedToLogical = BuildTransposedToLogical();

    private static ushort[] BuildLogicalToTransposed()
    {
        var map = new ushort[BlockSize];
        for (int row = 0; row < RowsPerLane; row++)
        {
            for (int lane = 0; lane < LaneCount; lane++)
            {
                int logical = GetFastLanesLogicalIndex(row, lane);
                int slot = row * LaneCount + lane;
                map[logical] = (ushort)slot;
            }
        }
        return map;
    }

    private static ushort[] BuildTransposedToLogical()
    {
        var inv = new ushort[BlockSize];
        for (int logical = 0; logical < BlockSize; logical++)
        {
            inv[LogicalToTransposed[logical]] = (ushort)logical;
        }
        return inv;
    }

    /// <summary>
    /// Computes the FastLanes transposed source index for a given (row, lane) in the 32x32 virtual register grid.
    /// Guarantees contiguous SIMD loads and optimal bit-parallel fusion with delta/RLE decoding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetFastLanesLogicalIndex(int row, int lane)
    {
        int orderIdx = Order8[row & 7];
        int rowGroup = row >> 3; // 0..3
        int laneGroup = lane >> 3; // 0..3
        int laneSub = lane & 7; // 0..7
        return (laneGroup * 256) + (laneSub * 32) + (rowGroup * 8) + orderIdx;
    }

    /// <summary>Returns the exact packed byte length for a 1024-value block at <paramref name="bitWidth"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetPackedByteLength(int bitWidth)
    {
        ValidateBitWidth(bitWidth);
        return bitWidth * (BlockSize / 8);
    }

    /// <summary>
    /// Transposes 1024 logical elements into the FLMM1024 interleaved lane layout.
    /// </summary>
    public static void Transpose(ReadOnlySpan<uint> logical, Span<uint> transposed)
    {
        if (logical.Length < BlockSize)
            throw new ArgumentException($"Source must contain at least {BlockSize} elements.", nameof(logical));
        if (transposed.Length < BlockSize)
            throw new ArgumentException($"Destination must contain at least {BlockSize} elements.", nameof(transposed));

        for (int i = 0; i < BlockSize; i++)
        {
            transposed[LogicalToTransposed[i]] = logical[i];
        }
    }

    /// <summary>
    /// Restores 1024 elements from the FLMM1024 interleaved lane layout back to logical order.
    /// </summary>
    public static void Untranspose(ReadOnlySpan<uint> transposed, Span<uint> logical)
    {
        if (transposed.Length < BlockSize)
            throw new ArgumentException($"Source must contain at least {BlockSize} elements.", nameof(transposed));
        if (logical.Length < BlockSize)
            throw new ArgumentException($"Destination must contain at least {BlockSize} elements.", nameof(logical));

        for (int slot = 0; slot < BlockSize; slot++)
        {
            logical[TransposedToLogical[slot]] = transposed[slot];
        }
    }

    /// <summary>
    /// Packs 1024 logical 32-bit unsigned integers into the FLMM1024 transposed bit-packed representation.
    /// </summary>
    public static void Pack1024(ReadOnlySpan<uint> source, Span<byte> destination, int bitWidth)
    {
        EnsureLittleEndian();
        ValidateBitWidth(bitWidth);
        if (source.Length < BlockSize)
            throw new ArgumentException($"Source must contain at least {BlockSize} elements.", nameof(source));
        int packedBytes = bitWidth * (BlockSize / 8);
        if (destination.Length < packedBytes)
            throw new ArgumentException($"Destination must contain at least {packedBytes} bytes.", nameof(destination));

        if (bitWidth == 0)
        {
            return;
        }

        if (bitWidth == 32)
        {
            Span<uint> dstWords = MemoryMarshal.Cast<byte, uint>(destination.Slice(0, packedBytes));
            for (int row = 0; row < RowsPerLane; row++)
            {
                int baseSlot = row * LaneCount;
                for (int lane = 0; lane < LaneCount; lane++)
                {
                    dstWords[baseSlot + lane] = source[TransposedToLogical[baseSlot + lane]];
                }
            }
            return;
        }

        Span<uint> words = MemoryMarshal.Cast<byte, uint>(destination.Slice(0, packedBytes));
        words.Clear();

        uint mask = (1u << bitWidth) - 1u;
        for (int lane = 0; lane < LaneCount; lane++)
        {
            for (int row = 0; row < RowsPerLane; row++)
            {
                uint val = source[TransposedToLogical[row * LaneCount + lane]] & mask;
                int bitPos = row * bitWidth;
                int wordRow = bitPos >> 5;
                int bitOffset = bitPos & 31;

                words[wordRow * LaneCount + lane] |= val << bitOffset;
                if (bitOffset + bitWidth > 32)
                {
                    words[(wordRow + 1) * LaneCount + lane] |= val >> (32 - bitOffset);
                }
            }
        }
    }

    /// <summary>
    /// Unpacks 1024 values from FLMM1024 bit-packed format into logical order using the best available SIMD ISA
    /// (<see cref="Vector512"/>, <see cref="Vector256"/>, <see cref="Vector128"/> / ARM64 AdvSimd, or scalar).
    /// </summary>
    public static void Unpack1024(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
    {
        EnsureLittleEndian();
        ValidateBitWidth(bitWidth);
        int packedBytes = bitWidth * (BlockSize / 8);
        if (packed.Length < packedBytes)
            throw new ArgumentException($"Packed input must contain at least {packedBytes} bytes.", nameof(packed));
        if (destination.Length < BlockSize)
            throw new ArgumentException($"Destination must contain at least {BlockSize} elements.", nameof(destination));

        if (bitWidth == 0)
        {
            destination.Slice(0, BlockSize).Clear();
            return;
        }

        Span<uint> transposed = stackalloc uint[BlockSize];
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(packed.Slice(0, packedBytes));

        if (bitWidth == 32)
        {
            words.Slice(0, BlockSize).CopyTo(transposed);
        }
        else if (Avx512F.IsSupported && Vector512.IsHardwareAccelerated)
        {
            UnpackTransposedVector512(words, transposed, bitWidth);
        }
        else if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            UnpackTransposedVector256(words, transposed, bitWidth);
        }
        else if (Sve.IsSupported && Vector<uint>.Count > Vector128<uint>.Count)
        {
            UnpackTransposedSve(words, transposed, bitWidth);
        }
        else if ((AdvSimd.IsSupported || Sse2.IsSupported) && Vector128.IsHardwareAccelerated)
        {
            UnpackTransposedVector128(words, transposed, bitWidth);
        }
        else if (Sve.IsSupported)
        {
            UnpackTransposedSve(words, transposed, bitWidth);
        }
        else
        {
            UnpackTransposedScalar(words, transposed, bitWidth);
        }

        Untranspose(transposed, destination);
    }

    /// <summary>Unpacks 1024 values from FLMM1024 format using <see cref="Vector512"/> (falls back to scalar if unavailable).</summary>
    /// <param name="packed">The packed input bytes.</param>
    /// <param name="destination">The destination span of at least 1024 elements.</param>
    /// <param name="bitWidth">The bit-width (0 to 32).</param>
    public static void Unpack1024Vector512(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
        => Unpack1024WithTier(packed, destination, bitWidth, tier: 512);

    /// <summary>Unpacks 1024 values from FLMM1024 format using <see cref="Vector256"/> (falls back to scalar if unavailable).</summary>
    /// <param name="packed">The packed input bytes.</param>
    /// <param name="destination">The destination span of at least 1024 elements.</param>
    /// <param name="bitWidth">The bit-width (0 to 32).</param>
    public static void Unpack1024Vector256(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
        => Unpack1024WithTier(packed, destination, bitWidth, tier: 256);

    /// <summary>Unpacks 1024 values from FLMM1024 format using <see cref="Vector128"/> (falls back to scalar if unavailable).</summary>
    /// <param name="packed">The packed input bytes.</param>
    /// <param name="destination">The destination span of at least 1024 elements.</param>
    /// <param name="bitWidth">The bit-width (0 to 32).</param>
    public static void Unpack1024Vector128(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
        => Unpack1024WithTier(packed, destination, bitWidth, tier: 128);

    /// <summary>Unpacks 1024 values from FLMM1024 format using Armv9 SVE predicated loops (falls back to scalar if unavailable).</summary>
    /// <param name="packed">The packed input bytes.</param>
    /// <param name="destination">The destination span of at least 1024 elements.</param>
    /// <param name="bitWidth">The bit-width (0 to 32).</param>
    public static void Unpack1024Sve(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
        => Unpack1024WithTier(packed, destination, bitWidth, tier: 1);

    private static void Unpack1024WithTier(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int tier)
    {
        EnsureLittleEndian();
        ValidateBitWidth(bitWidth);
        int packedBytes = bitWidth * (BlockSize / 8);
        if (packed.Length < packedBytes)
            throw new ArgumentException($"Packed input must contain at least {packedBytes} bytes.", nameof(packed));
        if (destination.Length < BlockSize)
            throw new ArgumentException($"Destination must contain at least {BlockSize} elements.", nameof(destination));
        if (bitWidth == 0)
        {
            destination.Slice(0, BlockSize).Clear();
            return;
        }

        Span<uint> transposed = stackalloc uint[BlockSize];
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(packed.Slice(0, packedBytes));
        if (bitWidth == 32)
        {
            words.Slice(0, BlockSize).CopyTo(transposed);
        }
        else if (tier == 512 && Avx512F.IsSupported && Vector512.IsHardwareAccelerated)
        {
            UnpackTransposedVector512(words, transposed, bitWidth);
        }
        else if (tier == 256 && Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            UnpackTransposedVector256(words, transposed, bitWidth);
        }
        else if (tier == 128 && (AdvSimd.IsSupported || Sse2.IsSupported) && Vector128.IsHardwareAccelerated)
        {
            UnpackTransposedVector128(words, transposed, bitWidth);
        }
        else if (tier == 1 && Sve.IsSupported)
        {
            UnpackTransposedSve(words, transposed, bitWidth);
        }
        else
        {
            UnpackTransposedScalar(words, transposed, bitWidth);
        }

        Untranspose(transposed, destination);
    }

    /// <summary>
    /// Reference scalar unpacker for FLMM1024 blocks (used for cross-ISA SIMD-vs-scalar parity verification).
    /// </summary>
    public static void Unpack1024Scalar(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
    {
        EnsureLittleEndian();
        ValidateBitWidth(bitWidth);
        int packedBytes = bitWidth * (BlockSize / 8);
        if (packed.Length < packedBytes)
            throw new ArgumentException($"Packed input must contain at least {packedBytes} bytes.", nameof(packed));
        if (destination.Length < BlockSize)
            throw new ArgumentException($"Destination must contain at least {BlockSize} elements.", nameof(destination));

        if (bitWidth == 0)
        {
            destination.Slice(0, BlockSize).Clear();
            return;
        }

        Span<uint> transposed = stackalloc uint[BlockSize];
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(packed.Slice(0, packedBytes));
        if (bitWidth == 32)
        {
            words.Slice(0, BlockSize).CopyTo(transposed);
        }
        else
        {
            UnpackTransposedScalar(words, transposed, bitWidth);
        }

        Untranspose(transposed, destination);
    }

    private static void UnpackTransposedScalar(ReadOnlySpan<uint> words, Span<uint> transposed, int bitWidth)
    {
        uint mask = (1u << bitWidth) - 1u;
        for (int row = 0; row < RowsPerLane; row++)
        {
            int bitPos = row * bitWidth;
            int wordRow = bitPos >> 5;
            int bitOffset = bitPos & 31;
            int dstBase = row * LaneCount;
            int srcBase = wordRow * LaneCount;

            if (bitOffset + bitWidth <= 32)
            {
                for (int lane = 0; lane < LaneCount; lane++)
                {
                    transposed[dstBase + lane] = (words[srcBase + lane] >> bitOffset) & mask;
                }
            }
            else
            {
                int remShift = 32 - bitOffset;
                int srcNext = srcBase + LaneCount;
                for (int lane = 0; lane < LaneCount; lane++)
                {
                    uint lo = words[srcBase + lane] >> bitOffset;
                    uint hi = words[srcNext + lane] << remShift;
                    transposed[dstBase + lane] = (lo | hi) & mask;
                }
            }
        }
    }

    private static void UnpackTransposedVector512(ReadOnlySpan<uint> words, Span<uint> transposed, int bitWidth)
    {
        Vector512<uint> maskVec = Vector512.Create((1u << bitWidth) - 1u);
        for (int row = 0; row < RowsPerLane; row++)
        {
            int bitPos = row * bitWidth;
            int wordRow = bitPos >> 5;
            int bitOffset = bitPos & 31;
            int dstBase = row * LaneCount;
            int srcBase = wordRow * LaneCount;

            Vector512<uint> lo0 = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)srcBase);
            Vector512<uint> lo1 = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)(srcBase + 16));

            if (bitOffset != 0)
            {
                lo0 = Vector512.ShiftRightLogical(lo0, bitOffset);
                lo1 = Vector512.ShiftRightLogical(lo1, bitOffset);
            }

            if (bitOffset + bitWidth > 32)
            {
                int remShift = 32 - bitOffset;
                int srcNext = srcBase + LaneCount;
                Vector512<uint> hi0 = Vector512.ShiftLeft(
                    Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)srcNext), remShift);
                Vector512<uint> hi1 = Vector512.ShiftLeft(
                    Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)(srcNext + 16)), remShift);
                lo0 |= hi0;
                lo1 |= hi1;
            }

            Vector512.BitwiseAnd(lo0, maskVec).StoreUnsafe(ref MemoryMarshal.GetReference(transposed), (nuint)dstBase);
            Vector512.BitwiseAnd(lo1, maskVec).StoreUnsafe(ref MemoryMarshal.GetReference(transposed), (nuint)(dstBase + 16));
        }
    }

    private static void UnpackTransposedVector256(ReadOnlySpan<uint> words, Span<uint> transposed, int bitWidth)
    {
        Vector256<uint> maskVec = Vector256.Create((1u << bitWidth) - 1u);
        for (int row = 0; row < RowsPerLane; row++)
        {
            int bitPos = row * bitWidth;
            int wordRow = bitPos >> 5;
            int bitOffset = bitPos & 31;
            int dstBase = row * LaneCount;
            int srcBase = wordRow * LaneCount;

            for (int seg = 0; seg < LaneCount; seg += 8)
            {
                Vector256<uint> v = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)(srcBase + seg));
                if (bitOffset != 0)
                {
                    v = Vector256.ShiftRightLogical(v, bitOffset);
                }
                if (bitOffset + bitWidth > 32)
                {
                    int remShift = 32 - bitOffset;
                    Vector256<uint> hi = Vector256.ShiftLeft(
                        Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)(srcBase + LaneCount + seg)),
                        remShift);
                    v |= hi;
                }
                Vector256.BitwiseAnd(v, maskVec).StoreUnsafe(ref MemoryMarshal.GetReference(transposed), (nuint)(dstBase + seg));
            }
        }
    }

    private static void UnpackTransposedVector128(ReadOnlySpan<uint> words, Span<uint> transposed, int bitWidth)
    {
        Vector128<uint> maskVec = Vector128.Create((1u << bitWidth) - 1u);
        for (int row = 0; row < RowsPerLane; row++)
        {
            int bitPos = row * bitWidth;
            int wordRow = bitPos >> 5;
            int bitOffset = bitPos & 31;
            int dstBase = row * LaneCount;
            int srcBase = wordRow * LaneCount;

            for (int seg = 0; seg < LaneCount; seg += 4)
            {
                Vector128<uint> v = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)(srcBase + seg));
                if (bitOffset != 0)
                {
                    v = Vector128.ShiftRightLogical(v, bitOffset);
                }
                if (bitOffset + bitWidth > 32)
                {
                    int remShift = 32 - bitOffset;
                    Vector128<uint> hi = Vector128.ShiftLeft(
                        Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)(srcBase + LaneCount + seg)),
                        remShift);
                    v |= hi;
                }
                Vector128.BitwiseAnd(v, maskVec).StoreUnsafe(ref MemoryMarshal.GetReference(transposed), (nuint)(dstBase + seg));
            }
        }
    }

    private static unsafe void UnpackTransposedSve(ReadOnlySpan<uint> words, Span<uint> transposed, int bitWidth)
    {
        int step = (int)Sve.Count32BitElements(SveMaskPattern.All);
        Vector<uint> maskVec = new((1u << bitWidth) - 1u);

        fixed (uint* pWords = words)
        fixed (uint* pDst = transposed)
        {
            for (int row = 0; row < RowsPerLane; row++)
            {
                int bitPos = row * bitWidth;
                int wordRow = bitPos >> 5;
                int bitOffset = bitPos & 31;
                int dstBase = row * LaneCount;
                int srcBase = wordRow * LaneCount;
                Vector<uint> vShiftR = new((uint)bitOffset);
                Vector<uint> vShiftL = new((uint)(32 - bitOffset));
                bool straddles = bitOffset + bitWidth > 32;

                for (int seg = 0; seg < LaneCount; seg += step)
                {
                    Vector<uint> pred = Sve.CreateWhileLessThanMask32Bit(seg, LaneCount);
                    Vector<uint> v = Sve.LoadVector(pred, pWords + srcBase + seg);
                    if (bitOffset != 0)
                    {
                        v = Sve.ShiftRightLogical(v, vShiftR);
                    }
                    if (straddles)
                    {
                        Vector<uint> hi = Sve.ShiftLeftLogical(Sve.LoadVector(pred, pWords + srcBase + LaneCount + seg), vShiftL);
                        v |= hi;
                    }
                    Sve.StoreAndZip(pred, pDst + dstBase + seg, v & maskVec);
                }
            }
        }
    }

    private static void ValidateBitWidth(int bitWidth)
    {
        if (bitWidth < 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 0 and 32.");
    }

    private static void EnsureLittleEndian()
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("FastLanesTransposed1024 requires a little-endian architecture.");
    }
}

#pragma warning restore SYSLIB5003
