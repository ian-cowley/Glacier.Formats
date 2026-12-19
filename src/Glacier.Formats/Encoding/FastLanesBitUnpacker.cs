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
/// Hardware-accelerated FastLanes SIMD bit-unpacking engine using Vector512, Vector256, and scalar fallbacks.
/// Unpacks 16 32-bit integer lanes or 8 64-bit integer lanes at peak hardware throughput.
/// </summary>
public sealed partial class FastLanesBitUnpacker : IFastLanesBitUnpacker
{
    private static readonly FastLanesBitUnpacker s_default = new();

    /// <summary>
    /// Gets the default singleton <see cref="FastLanesBitUnpacker"/> instance.
    /// </summary>
    public static FastLanesBitUnpacker Default => s_default;

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Unpack16Lanes(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
    {
        Unpack16(packed, destination, bitWidth);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Unpack16Lanes(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int laneOffset)
    {
        if (laneOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(laneOffset), "Lane offset cannot be negative.");

        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 32.");

        if (destination.Length < 16)
            throw new ArgumentException("Destination span must have at least 16 elements.", nameof(destination));

        long totalStartBit = (long)laneOffset * bitWidth;
        long requiredBytesLong = ((totalStartBit + 16L * bitWidth) + 7) >> 3;
        if (packed.Length < requiredBytesLong)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytesLong}, Actual: {packed.Length}", nameof(packed));

        int byteOffset = checked((int)(totalStartBit >> 3));
        int bitRemainder = (int)(totalStartBit & 7);

        if (bitRemainder == 0)
        {
            Unpack16(packed.Slice(byteOffset), destination, bitWidth);
        }
        else
        {
            Unpack16_Scalar(packed.Slice(byteOffset), destination, bitWidth, bitRemainder);
        }
    }

    /// <summary>
    /// Unpacks 16 32-bit lanes of the specified bit-width using the optimal hardware SIMD path.
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 16 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Unpack16(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
    {
        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 32.");

        if (destination.Length < 16)
            throw new ArgumentException("Destination span must have at least 16 elements.", nameof(destination));

        int requiredBytes = (16 * bitWidth + 7) >> 3;
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        // 32-bit direct cast
        if (bitWidth == 32)
        {
            MemoryMarshal.Cast<byte, uint>(packed[..64]).CopyTo(destination[..16]);
            return;
        }

        // SIMD Dispatch Hierarchy
        if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported)
        {
            Unpack16_Vector512(packed, destination, bitWidth, requiredBytes);
        }
        else if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
        {
            Unpack16_Vector256(packed, destination, bitWidth, requiredBytes);
        }
        else if (Sve.IsSupported && Vector<uint>.Count > Vector128<uint>.Count)
        {
            Unpack16_Sve(packed, destination, bitWidth, requiredBytes);
        }
        else if (AdvSimd.Arm64.IsSupported)
        {
            Unpack16_AdvSimd(packed, destination, bitWidth, requiredBytes);
        }
        else if (Sve.IsSupported)
        {
            Unpack16_Sve(packed, destination, bitWidth, requiredBytes);
        }
        else
        {
            Unpack16_Scalar(packed, destination, bitWidth);
        }
    }

    /// <summary>
    /// Unpacks 16 32-bit lanes using AVX-512F instructions (with scalar fallback when AVX-512F is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 16 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    /// <param name="requiredBytes">Minimum byte count required for 16 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack16_Vector512(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 32.");

        if (destination.Length < 16)
            throw new ArgumentException("Destination span must have at least 16 elements.", nameof(destination));

        int minRequired = (16 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");

        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        if (!Vector512.IsHardwareAccelerated || !Avx512F.IsSupported)
        {
            Unpack16_Scalar(packed, destination, bitWidth);
            return;
        }

        Vector512<uint> vPacked;
        if (packed.Length >= 64)
        {
            vPacked = Vector512.LoadUnsafe(ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(packed)));
        }
        else
        {
            Span<byte> pad = stackalloc byte[64];
            packed[..requiredBytes].CopyTo(pad);
            vPacked = Vector512.LoadUnsafe(ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(pad)));
        }

        ref readonly var table = ref s_bitWidthTables32[bitWidth];

        // 1. Permute 32-bit dwords to lane positions
        Vector512<uint> dwords = Avx512F.PermuteVar16x32(vPacked, table.DwordIndices);

        // 2. Variable right shift
        Vector512<uint> shifted = Avx512F.ShiftRightLogicalVariable(dwords, table.ShiftAmounts);

        // 3. Resolve straddling dword boundaries if applicable
        if (table.HasStraddles)
        {
            Vector512<uint> dwordsNext = Avx512F.PermuteVar16x32(vPacked, table.DwordIndicesNext);
            Vector512<uint> shiftedNext = Avx512F.ShiftLeftLogicalVariable(dwordsNext, table.ShiftLeftAmounts);
            Vector512<uint> straddleBits = Vector512.BitwiseAnd(shiftedNext, table.StraddleMask);
            shifted = Vector512.BitwiseOr(shifted, straddleBits);
        }

        // 4. Uniform value mask
        Vector512<uint> result = Vector512.BitwiseAnd(shifted, table.ValueMask);
        result.CopyTo(destination);
    }

    /// <summary>
    /// Unpacks 16 32-bit lanes using AVX2 instructions across all bit-widths 1..32 (with scalar fallback when AVX2 is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 16 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    /// <param name="requiredBytes">Minimum byte count required for 16 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack16_Vector256(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 32.");

        if (destination.Length < 16)
            throw new ArgumentException("Destination span must have at least 16 elements.", nameof(destination));

        int minRequired = (16 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");

        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        if (bitWidth == 32)
        {
            MemoryMarshal.Cast<byte, uint>(packed[..64]).CopyTo(destination[..16]);
            return;
        }

        if (!Vector256.IsHardwareAccelerated || !Avx2.IsSupported)
        {
            Unpack16_Scalar(packed, destination, bitWidth);
            return;
        }

        ref readonly var table = ref s_bitWidthTables32[bitWidth];

        if (bitWidth <= 16)
        {
            Vector256<uint> vLow;
            if (packed.Length >= 32)
            {
                vLow = Vector256.LoadUnsafe(ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(packed)));
            }
            else
            {
                Span<byte> pad = stackalloc byte[32];
                packed[..requiredBytes].CopyTo(pad);
                vLow = Vector256.LoadUnsafe(ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(pad)));
            }

            Vector256<uint> dwords0 = Avx2.PermuteVar8x32(vLow, table.DwordIndices.GetLower());
            Vector256<uint> shifted0 = Avx2.ShiftRightLogicalVariable(dwords0, table.ShiftAmounts.GetLower());
            if (table.HasStraddles)
            {
                Vector256<uint> dwordsNext0 = Avx2.PermuteVar8x32(vLow, table.DwordIndicesNext.GetLower());
                Vector256<uint> shiftedNext0 = Avx2.ShiftLeftLogicalVariable(dwordsNext0, table.ShiftLeftAmounts.GetLower());
                shifted0 = Vector256.BitwiseOr(shifted0, Vector256.BitwiseAnd(shiftedNext0, table.StraddleMask.GetLower()));
            }
            Vector256.BitwiseAnd(shifted0, table.ValueMask.GetLower()).CopyTo(destination[..8]);

            Vector256<uint> dwords1 = Avx2.PermuteVar8x32(vLow, table.DwordIndices.GetUpper());
            Vector256<uint> shifted1 = Avx2.ShiftRightLogicalVariable(dwords1, table.ShiftAmounts.GetUpper());
            if (table.HasStraddles)
            {
                Vector256<uint> dwordsNext1 = Avx2.PermuteVar8x32(vLow, table.DwordIndicesNext.GetUpper());
                Vector256<uint> shiftedNext1 = Avx2.ShiftLeftLogicalVariable(dwordsNext1, table.ShiftLeftAmounts.GetUpper());
                shifted1 = Vector256.BitwiseOr(shifted1, Vector256.BitwiseAnd(shiftedNext1, table.StraddleMask.GetUpper()));
            }
            Vector256.BitwiseAnd(shifted1, table.ValueMask.GetUpper()).CopyTo(destination.Slice(8, 8));
            return;
        }

        // bitWidth 17..31 spans dwords 0..15 across vLow (0..7) and vHigh (8..15)
        Vector256<uint> vLo;
        Vector256<uint> vHi;
        if (packed.Length >= 64)
        {
            ref uint srcU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(packed));
            vLo = Vector256.LoadUnsafe(ref srcU32);
            vHi = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcU32, 8));
        }
        else
        {
            Span<byte> pad = stackalloc byte[64];
            packed[..requiredBytes].CopyTo(pad);
            ref uint srcU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(pad));
            vLo = Vector256.LoadUnsafe(ref srcU32);
            vHi = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcU32, 8));
        }

        // Lower 8 lanes always reside completely within vLo (max dwordNext = 7 for 7 * 31)
        Vector256<uint> loDwords = Avx2.PermuteVar8x32(vLo, table.DwordIndices.GetLower());
        Vector256<uint> loShifted = Avx2.ShiftRightLogicalVariable(loDwords, table.ShiftAmounts.GetLower());
        if (table.HasStraddles)
        {
            Vector256<uint> loNext = Avx2.PermuteVar8x32(vLo, table.DwordIndicesNext.GetLower());
            Vector256<uint> loShiftedNext = Avx2.ShiftLeftLogicalVariable(loNext, table.ShiftLeftAmounts.GetLower());
            loShifted = Vector256.BitwiseOr(loShifted, Vector256.BitwiseAnd(loShiftedNext, table.StraddleMask.GetLower()));
        }
        Vector256.BitwiseAnd(loShifted, table.ValueMask.GetLower()).CopyTo(destination[..8]);

        // Upper 8 lanes blend permuted dwords from vLo and vHi
        Vector256<uint> hiPermLo = Avx2.PermuteVar8x32(vLo, table.UpperDwordIndicesMod8);
        Vector256<uint> hiPermHi = Avx2.PermuteVar8x32(vHi, table.UpperDwordIndicesMod8);
        Vector256<uint> hiDwords = Vector256.ConditionalSelect(table.UpperFromHighMask, hiPermHi, hiPermLo);
        Vector256<uint> hiShifted = Avx2.ShiftRightLogicalVariable(hiDwords, table.ShiftAmounts.GetUpper());
        if (table.HasStraddles)
        {
            Vector256<uint> hiNextLo = Avx2.PermuteVar8x32(vLo, table.UpperDwordIndicesNextMod8);
            Vector256<uint> hiNextHi = Avx2.PermuteVar8x32(vHi, table.UpperDwordIndicesNextMod8);
            Vector256<uint> hiNext = Vector256.ConditionalSelect(table.UpperNextFromHighMask, hiNextHi, hiNextLo);
            Vector256<uint> hiShiftedNext = Avx2.ShiftLeftLogicalVariable(hiNext, table.ShiftLeftAmounts.GetUpper());
            hiShifted = Vector256.BitwiseOr(hiShifted, Vector256.BitwiseAnd(hiShiftedNext, table.StraddleMask.GetUpper()));
        }
        Vector256.BitwiseAnd(hiShifted, table.ValueMask.GetUpper()).CopyTo(destination.Slice(8, 8));
    }

    /// <summary>
    /// Unpacks 16 32-bit lanes using Armv9 SVE scalable gather and variable shifts (with scalar fallback when SVE is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 16 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    /// <param name="requiredBytes">Minimum byte count required for 16 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe void Unpack16_Sve(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 32.");
        if (destination.Length < 16)
            throw new ArgumentException("Destination span must have at least 16 elements.", nameof(destination));
        int minRequired = (16 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));
        if (bitWidth == 32)
        {
            MemoryMarshal.Cast<byte, uint>(packed[..64]).CopyTo(destination[..16]);
            return;
        }
        if (!Sve.IsSupported)
        {
            Unpack16_Scalar(packed, destination, bitWidth);
            return;
        }

        uint* pad = stackalloc uint[16];
        Span<byte> padBytes = new(pad, 64);
        if (packed.Length >= 64)
        {
            packed[..64].CopyTo(padBytes);
        }
        else
        {
            padBytes.Clear();
            packed[..requiredBytes].CopyTo(padBytes);
        }

        ref readonly var table = ref s_bitWidthTables32[bitWidth];
        int step = (int)Sve.Count32BitElements(SveMaskPattern.All);
        Vector<uint> maskVal = new(bitWidth == 32 ? uint.MaxValue : ((1u << bitWidth) - 1u));

        fixed (uint* pDwords = table.DwordIndicesArray)
        fixed (uint* pShifts = table.ShiftAmountsArray)
        fixed (uint* pDwordsNext = table.DwordIndicesNextArray)
        fixed (uint* pShiftsLeft = table.ShiftLeftAmountsArray)
        fixed (uint* pStraddleMask = table.StraddleMaskArray)
        fixed (uint* pDst = destination)
        {
            for (int i = 0; i < 16; i += step)
            {
                Vector<uint> pred = Sve.CreateWhileLessThanMask32Bit(i, 16);
                Vector<uint> dwIdx = Sve.LoadVector(pred, pDwords + i);
                Vector<uint> sh = Sve.LoadVector(pred, pShifts + i);
                Vector<uint> val = Sve.ShiftRightLogical(Sve.GatherVector(pred, pad, dwIdx), sh);
                if (table.HasStraddles)
                {
                    Vector<uint> dwNext = Sve.LoadVector(pred, pDwordsNext + i);
                    Vector<uint> shL = Sve.LoadVector(pred, pShiftsLeft + i);
                    Vector<uint> sMask = Sve.LoadVector(pred, pStraddleMask + i);
                    Vector<uint> hi = Sve.ShiftLeftLogical(Sve.GatherVector(pred, pad, dwNext), shL) & sMask;
                    val |= hi;
                }
                Sve.StoreAndZip(pred, pDst + i, val & maskVal);
            }
        }
    }

    /// <summary>
    /// Unpacks 16 32-bit lanes using ARM64 AdvSimd 64-byte <c>TBL</c> and signed variable shifts (falls back to scalar when AdvSimd64 is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 16 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    /// <param name="requiredBytes">Minimum byte count required for 16 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack16_AdvSimd(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 32.");
        if (destination.Length < 16)
            throw new ArgumentException("Destination span must have at least 16 elements.", nameof(destination));
        int minRequired = (16 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));
        if (bitWidth == 32)
        {
            MemoryMarshal.Cast<byte, uint>(packed[..64]).CopyTo(destination[..16]);
            return;
        }
        if (!AdvSimd.Arm64.IsSupported)
        {
            Unpack16_Scalar(packed, destination, bitWidth);
            return;
        }

        Vector128<byte> v0, v1, v2, v3;
        if (packed.Length >= 64)
        {
            ref byte rSrc = ref MemoryMarshal.GetReference(packed);
            v0 = Vector128.LoadUnsafe(ref rSrc);
            v1 = Vector128.LoadUnsafe(ref rSrc, 16);
            v2 = Vector128.LoadUnsafe(ref rSrc, 32);
            v3 = Vector128.LoadUnsafe(ref rSrc, 48);
        }
        else
        {
            Span<byte> pad = stackalloc byte[64];
            pad.Clear();
            packed[..requiredBytes].CopyTo(pad);
            ref byte rPad = ref MemoryMarshal.GetReference(pad);
            v0 = Vector128.LoadUnsafe(ref rPad);
            v1 = Vector128.LoadUnsafe(ref rPad, 16);
            v2 = Vector128.LoadUnsafe(ref rPad, 32);
            v3 = Vector128.LoadUnsafe(ref rPad, 48);
        }

        var tbl = (v0, v1, v2, v3);

        ref readonly var t = ref s_bitWidthTables32[bitWidth];
        Vector128<uint> maskVec = Vector128.Create(bitWidth == 32 ? uint.MaxValue : ((1u << bitWidth) - 1u));
        ref uint rDst = ref MemoryMarshal.GetReference(destination);

        Unpack4_AdvSimd(tbl, t.BytePerm0, t.StraddleBytePerm0, t.NegShift0, t.StraddleShiftLeft0, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst);
        Unpack4_AdvSimd(tbl, t.BytePerm1, t.StraddleBytePerm1, t.NegShift1, t.StraddleShiftLeft1, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst, 4);
        Unpack4_AdvSimd(tbl, t.BytePerm2, t.StraddleBytePerm2, t.NegShift2, t.StraddleShiftLeft2, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst, 8);
        Unpack4_AdvSimd(tbl, t.BytePerm3, t.StraddleBytePerm3, t.NegShift3, t.StraddleShiftLeft3, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst, 12);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Unpack4_AdvSimd(
        (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>) tbl,
        Vector128<byte> bytePerm,
        Vector128<byte> straddlePerm,
        Vector128<int> negShift,
        Vector128<int> straddleShiftLeft,
        bool hasByteStraddles,
        Vector128<uint> maskVec)
    {
        Vector128<uint> val = AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(tbl, bytePerm).AsUInt32(), negShift);
        if (hasByteStraddles)
        {
            Vector128<uint> hi = AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(tbl, straddlePerm).AsUInt32(), straddleShiftLeft);
            val |= hi;
        }
        return val & maskVec;
    }

    /// <summary>Portable reference execution of the ARM64 64-byte TBL tables for cross-ISA CI testing.</summary>
    internal static void Unpack16_BytePermReference(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int requiredBytes)
    {
        Span<byte> pad = stackalloc byte[64];
        if (packed.Length >= 64) packed[..64].CopyTo(pad);
        else { pad.Clear(); packed[..requiredBytes].CopyTo(pad); }

        ref readonly var t = ref s_bitWidthTables32[bitWidth];
        uint mask = bitWidth == 32 ? uint.MaxValue : ((1u << bitWidth) - 1u);
        Unpack4_BytePermRef(pad, t.BytePerm0, t.StraddleBytePerm0, t.NegShift0, t.StraddleShiftLeft0, t.HasByteStraddles, mask, destination.Slice(0, 4));
        Unpack4_BytePermRef(pad, t.BytePerm1, t.StraddleBytePerm1, t.NegShift1, t.StraddleShiftLeft1, t.HasByteStraddles, mask, destination.Slice(4, 4));
        Unpack4_BytePermRef(pad, t.BytePerm2, t.StraddleBytePerm2, t.NegShift2, t.StraddleShiftLeft2, t.HasByteStraddles, mask, destination.Slice(8, 4));
        Unpack4_BytePermRef(pad, t.BytePerm3, t.StraddleBytePerm3, t.NegShift3, t.StraddleShiftLeft3, t.HasByteStraddles, mask, destination.Slice(12, 4));
    }

    private static void Unpack4_BytePermRef(
        ReadOnlySpan<byte> pad,
        Vector128<byte> bytePerm,
        Vector128<byte> straddlePerm,
        Vector128<int> negShift,
        Vector128<int> straddleShiftLeft,
        bool hasByteStraddles,
        uint mask,
        Span<uint> dst)
    {
        for (int lane = 0; lane < 4; lane++)
        {
            uint lo = 0;
            uint hi = 0;
            for (int b = 0; b < 4; b++)
            {
                byte p0 = bytePerm.GetElement(lane * 4 + b);
                if (p0 < 64) lo |= (uint)pad[p0] << (b * 8);
                byte p1 = straddlePerm.GetElement(lane * 4 + b);
                if (p1 < 64) hi |= (uint)pad[p1] << (b * 8);
            }
            int ns = negShift.GetElement(lane);
            uint val = ns < 0 ? (lo >> -ns) : (lo << ns);
            if (hasByteStraddles)
            {
                int sl = straddleShiftLeft.GetElement(lane);
                val |= sl >= 32 ? 0u : (hi << sl);
            }
            dst[lane] = val & mask;
        }
    }

    /// <summary>
    /// Scalar fallback unpacking 16 32-bit lanes starting at bit offset 0.
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 16 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static unsafe void Unpack16_Scalar(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
    {
        Unpack16_Scalar(packed, destination, bitWidth, 0);
    }

    /// <summary>
    /// Scalar fallback unpacking 16 32-bit lanes starting at <paramref name="initialBitOffset"/>.
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 16 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    /// <param name="initialBitOffset">Non-negative bit offset within <paramref name="packed"/> where lane 0 starts.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static unsafe void Unpack16_Scalar(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth, int initialBitOffset)
    {
        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 32.");

        if (initialBitOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(initialBitOffset), "Initial bit offset cannot be negative.");

        if (destination.Length < 16)
            throw new ArgumentException("Destination span must have at least 16 elements.", nameof(destination));

        long requiredBytes = ((long)initialBitOffset + 16L * bitWidth + 7) >> 3;
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        uint mask = bitWidth == 32 ? uint.MaxValue : ((1u << bitWidth) - 1u);
        long bitOffset = initialBitOffset;

        fixed (byte* pSrc = packed)
        {
            for (int lane = 0; lane < 16; lane++)
            {
                int byteStart = (int)(bitOffset >> 3);
                int bitInByte = (int)(bitOffset & 7);

                ulong accumulator = 0;
                int bytesLeft = packed.Length - byteStart;
                for (int b = 0; b < 8 && b < bytesLeft; b++)
                {
                    accumulator |= ((ulong)pSrc[byteStart + b]) << (b * 8);
                }

                destination[lane] = (uint)((accumulator >> bitInByte) & mask);
                bitOffset += bitWidth;
            }
        }
    }

    // =========================================================================
    // 64-BIT UNPACKING (8 LANES)
    // =========================================================================

    /// <summary>
    /// Unpacks 8 64-bit lanes of the specified bit-width using the optimal hardware SIMD path.
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 8 unpacked 64-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 64).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Unpack8Lanes64(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth)
    {
        if (bitWidth <= 0 || bitWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 64.");

        if (destination.Length < 8)
            throw new ArgumentException("Destination span must have at least 8 elements.", nameof(destination));

        int requiredBytes = (8 * bitWidth + 7) >> 3;
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        if (bitWidth == 64)
        {
            MemoryMarshal.Cast<byte, ulong>(packed[..64]).CopyTo(destination[..8]);
            return;
        }

        if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported)
        {
            Unpack8_64_Vector512(packed, destination, bitWidth, requiredBytes);
        }
        else if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
        {
            Unpack8_64_Vector256(packed, destination, bitWidth, requiredBytes);
        }
        else if (Sve.IsSupported && Vector<ulong>.Count > Vector128<ulong>.Count)
        {
            Unpack8_64_Sve(packed, destination, bitWidth, requiredBytes);
        }
        else if (AdvSimd.Arm64.IsSupported)
        {
            Unpack8_64_AdvSimd(packed, destination, bitWidth, requiredBytes);
        }
        else if (Sve.IsSupported)
        {
            Unpack8_64_Sve(packed, destination, bitWidth, requiredBytes);
        }
        else
        {
            Unpack8_64_Scalar(packed, destination, bitWidth);
        }
    }

    /// <summary>
    /// Unpacks 8 64-bit lanes using AVX-512F instructions (with scalar fallback when AVX-512F is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 8 unpacked 64-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 64).</param>
    /// <param name="requiredBytes">Minimum byte count required for 8 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack8_64_Vector512(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 64.");

        if (destination.Length < 8)
            throw new ArgumentException("Destination span must have at least 8 elements.", nameof(destination));

        int minRequired = (8 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");

        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        if (!Vector512.IsHardwareAccelerated || !Avx512F.IsSupported)
        {
            Unpack8_64_Scalar(packed, destination, bitWidth);
            return;
        }

        Vector512<ulong> vPacked;
        if (packed.Length >= 64)
        {
            vPacked = Vector512.LoadUnsafe(ref Unsafe.As<byte, ulong>(ref MemoryMarshal.GetReference(packed)));
        }
        else
        {
            Span<byte> pad = stackalloc byte[64];
            packed[..requiredBytes].CopyTo(pad);
            vPacked = Vector512.LoadUnsafe(ref Unsafe.As<byte, ulong>(ref MemoryMarshal.GetReference(pad)));
        }

        ref readonly var table = ref s_bitWidthTables64[bitWidth];

        Vector512<ulong> qwords = Avx512F.PermuteVar8x64(vPacked, table.QwordIndices);
        Vector512<ulong> shifted = Avx512F.ShiftRightLogicalVariable(qwords, table.ShiftAmounts);

        if (table.HasStraddles)
        {
            Vector512<ulong> qwordsNext = Avx512F.PermuteVar8x64(vPacked, table.QwordIndicesNext);
            Vector512<ulong> shiftedNext = Avx512F.ShiftLeftLogicalVariable(qwordsNext, table.ShiftLeftAmounts);
            Vector512<ulong> straddleBits = Vector512.BitwiseAnd(shiftedNext, table.StraddleMask);
            shifted = Vector512.BitwiseOr(shifted, straddleBits);
        }

        Vector512<ulong> result = Vector512.BitwiseAnd(shifted, table.ValueMask);
        result.CopyTo(destination);
    }

    /// <summary>
    /// Unpacks 8 64-bit lanes using AVX2 instructions (with scalar fallback when AVX2 is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 8 unpacked 64-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 64).</param>
    /// <param name="requiredBytes">Minimum byte count required for 8 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack8_64_Vector256(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 64.");

        if (destination.Length < 8)
            throw new ArgumentException("Destination span must have at least 8 elements.", nameof(destination));

        int minRequired = (8 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");

        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        if (bitWidth == 64)
        {
            MemoryMarshal.Cast<byte, ulong>(packed[..64]).CopyTo(destination[..8]);
            return;
        }

        if (!Vector256.IsHardwareAccelerated || !Avx2.IsSupported)
        {
            Unpack8_64_Scalar(packed, destination, bitWidth);
            return;
        }

        Vector256<uint> vLo;
        Vector256<uint> vHi;
        if (packed.Length >= 64)
        {
            ref uint srcU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(packed));
            vLo = Vector256.LoadUnsafe(ref srcU32);
            vHi = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcU32, 8));
        }
        else
        {
            Span<byte> pad = stackalloc byte[64];
            packed[..requiredBytes].CopyTo(pad);
            ref uint srcU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(pad));
            vLo = Vector256.LoadUnsafe(ref srcU32);
            vHi = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcU32, 8));
        }

        ref readonly var table = ref s_bitWidthTables64[bitWidth];

        // Lanes 0..3
        Vector256<ulong> q0Lo = Avx2.PermuteVar8x32(vLo, table.LoDwordIndicesMod8).AsUInt64();
        Vector256<ulong> q0Hi = Avx2.PermuteVar8x32(vHi, table.LoDwordIndicesMod8).AsUInt64();
        Vector256<ulong> q0 = Vector256.ConditionalSelect(table.LoFromHighMask, q0Hi, q0Lo);
        Vector256<ulong> s0 = Avx2.ShiftRightLogicalVariable(q0, table.ShiftAmounts.GetLower());
        if (table.HasStraddles)
        {
            Vector256<ulong> qn0Lo = Avx2.PermuteVar8x32(vLo, table.LoDwordIndicesNextMod8).AsUInt64();
            Vector256<ulong> qn0Hi = Avx2.PermuteVar8x32(vHi, table.LoDwordIndicesNextMod8).AsUInt64();
            Vector256<ulong> qn0 = Vector256.ConditionalSelect(table.LoNextFromHighMask, qn0Hi, qn0Lo);
            Vector256<ulong> sn0 = Avx2.ShiftLeftLogicalVariable(qn0, table.ShiftLeftAmounts.GetLower());
            s0 = Vector256.BitwiseOr(s0, Vector256.BitwiseAnd(sn0, table.StraddleMask.GetLower()));
        }
        Vector256.BitwiseAnd(s0, table.ValueMask.GetLower()).CopyTo(destination[..4]);

        // Lanes 4..7
        Vector256<ulong> q1Lo = Avx2.PermuteVar8x32(vLo, table.HiDwordIndicesMod8).AsUInt64();
        Vector256<ulong> q1Hi = Avx2.PermuteVar8x32(vHi, table.HiDwordIndicesMod8).AsUInt64();
        Vector256<ulong> q1 = Vector256.ConditionalSelect(table.HiFromHighMask, q1Hi, q1Lo);
        Vector256<ulong> s1 = Avx2.ShiftRightLogicalVariable(q1, table.ShiftAmounts.GetUpper());
        if (table.HasStraddles)
        {
            Vector256<ulong> qn1Lo = Avx2.PermuteVar8x32(vLo, table.HiDwordIndicesNextMod8).AsUInt64();
            Vector256<ulong> qn1Hi = Avx2.PermuteVar8x32(vHi, table.HiDwordIndicesNextMod8).AsUInt64();
            Vector256<ulong> qn1 = Vector256.ConditionalSelect(table.HiNextFromHighMask, qn1Hi, qn1Lo);
            Vector256<ulong> sn1 = Avx2.ShiftLeftLogicalVariable(qn1, table.ShiftLeftAmounts.GetUpper());
            s1 = Vector256.BitwiseOr(s1, Vector256.BitwiseAnd(sn1, table.StraddleMask.GetUpper()));
        }
        Vector256.BitwiseAnd(s1, table.ValueMask.GetUpper()).CopyTo(destination.Slice(4, 4));
    }

    /// <summary>
    /// Unpacks 8 64-bit lanes using Armv9 SVE scalable gather and variable shifts (with scalar fallback when SVE is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 8 unpacked 64-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 64).</param>
    /// <param name="requiredBytes">Minimum byte count required for 8 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe void Unpack8_64_Sve(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 64.");
        if (destination.Length < 8)
            throw new ArgumentException("Destination span must have at least 8 elements.", nameof(destination));
        int minRequired = (8 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));
        if (bitWidth == 64)
        {
            MemoryMarshal.Cast<byte, ulong>(packed[..64]).CopyTo(destination[..8]);
            return;
        }
        if (!Sve.IsSupported)
        {
            Unpack8_64_Scalar(packed, destination, bitWidth);
            return;
        }

        ulong* pad = stackalloc ulong[8];
        Span<byte> padBytes = new(pad, 64);
        if (packed.Length >= 64)
        {
            packed[..64].CopyTo(padBytes);
        }
        else
        {
            padBytes.Clear();
            packed[..requiredBytes].CopyTo(padBytes);
        }

        ref readonly var table = ref s_bitWidthTables64[bitWidth];
        int step = (int)Sve.Count64BitElements(SveMaskPattern.All);
        Vector<ulong> maskVal = new(bitWidth == 64 ? ulong.MaxValue : ((1UL << bitWidth) - 1UL));

        fixed (ulong* pQwords = table.QwordIndicesArray)
        fixed (ulong* pShifts = table.ShiftAmountsArray)
        fixed (ulong* pQwordsNext = table.QwordIndicesNextArray)
        fixed (ulong* pShiftsLeft = table.ShiftLeftAmountsArray)
        fixed (ulong* pStraddleMask = table.StraddleMaskArray)
        fixed (ulong* pDst = destination)
        {
            for (int i = 0; i < 8; i += step)
            {
                Vector<ulong> pred = Sve.CreateWhileLessThanMask64Bit(i, 8);
                Vector<ulong> qwIdx = Sve.LoadVector(pred, pQwords + i);
                Vector<ulong> sh = Sve.LoadVector(pred, pShifts + i);
                Vector<ulong> val = Sve.ShiftRightLogical(Sve.GatherVector(pred, pad, qwIdx), sh);
                if (table.HasStraddles)
                {
                    Vector<ulong> qwNext = Sve.LoadVector(pred, pQwordsNext + i);
                    Vector<ulong> shL = Sve.LoadVector(pred, pShiftsLeft + i);
                    Vector<ulong> sMask = Sve.LoadVector(pred, pStraddleMask + i);
                    Vector<ulong> hi = Sve.ShiftLeftLogical(Sve.GatherVector(pred, pad, qwNext), shL) & sMask;
                    val |= hi;
                }
                Sve.StoreAndZip(pred, pDst + i, val & maskVal);
            }
        }
    }

    /// <summary>
    /// Unpacks 8 64-bit lanes using ARM64 AdvSimd 64-byte <c>TBL</c> and signed variable shifts (falls back to scalar when AdvSimd64 is unavailable).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 8 unpacked 64-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 64).</param>
    /// <param name="requiredBytes">Minimum byte count required for 8 lanes at <paramref name="bitWidth"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack8_64_AdvSimd(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth, int requiredBytes)
    {
        if (bitWidth <= 0 || bitWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 64.");
        if (destination.Length < 8)
            throw new ArgumentException("Destination span must have at least 8 elements.", nameof(destination));
        int minRequired = (8 * bitWidth + 7) >> 3;
        if (requiredBytes < minRequired)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), $"Required bytes must be at least {minRequired}.");
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));
        if (bitWidth == 64)
        {
            MemoryMarshal.Cast<byte, ulong>(packed[..64]).CopyTo(destination[..8]);
            return;
        }
        if (!AdvSimd.Arm64.IsSupported)
        {
            Unpack8_64_Scalar(packed, destination, bitWidth);
            return;
        }

        Vector128<byte> v0, v1, v2, v3;
        if (packed.Length >= 64)
        {
            ref byte rSrc = ref MemoryMarshal.GetReference(packed);
            v0 = Vector128.LoadUnsafe(ref rSrc);
            v1 = Vector128.LoadUnsafe(ref rSrc, 16);
            v2 = Vector128.LoadUnsafe(ref rSrc, 32);
            v3 = Vector128.LoadUnsafe(ref rSrc, 48);
        }
        else
        {
            Span<byte> pad = stackalloc byte[64];
            pad.Clear();
            packed[..requiredBytes].CopyTo(pad);
            ref byte rPad = ref MemoryMarshal.GetReference(pad);
            v0 = Vector128.LoadUnsafe(ref rPad);
            v1 = Vector128.LoadUnsafe(ref rPad, 16);
            v2 = Vector128.LoadUnsafe(ref rPad, 32);
            v3 = Vector128.LoadUnsafe(ref rPad, 48);
        }

        var tbl = (v0, v1, v2, v3);

        ref readonly var t = ref s_bitWidthTables64[bitWidth];
        Vector128<ulong> maskVec = Vector128.Create(bitWidth == 64 ? ulong.MaxValue : ((1UL << bitWidth) - 1UL));
        ref ulong rDst = ref MemoryMarshal.GetReference(destination);

        Unpack2_64_AdvSimd(tbl, t.BytePerm0, t.StraddleBytePerm0, t.NegShift0, t.StraddleShiftLeft0, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst);
        Unpack2_64_AdvSimd(tbl, t.BytePerm1, t.StraddleBytePerm1, t.NegShift1, t.StraddleShiftLeft1, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst, 2);
        Unpack2_64_AdvSimd(tbl, t.BytePerm2, t.StraddleBytePerm2, t.NegShift2, t.StraddleShiftLeft2, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst, 4);
        Unpack2_64_AdvSimd(tbl, t.BytePerm3, t.StraddleBytePerm3, t.NegShift3, t.StraddleShiftLeft3, t.HasByteStraddles, maskVec).StoreUnsafe(ref rDst, 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Unpack2_64_AdvSimd(
        (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>) tbl,
        Vector128<byte> bytePerm,
        Vector128<byte> straddlePerm,
        Vector128<long> negShift,
        Vector128<long> straddleShiftLeft,
        bool hasByteStraddles,
        Vector128<ulong> maskVec)
    {
        Vector128<ulong> val = AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(tbl, bytePerm).AsUInt64(), negShift);
        if (hasByteStraddles)
        {
            Vector128<ulong> hi = AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(tbl, straddlePerm).AsUInt64(), straddleShiftLeft);
            val |= hi;
        }
        return val & maskVec;
    }

    /// <summary>Portable reference execution of the ARM64 64-byte TBL 64-bit tables for cross-ISA CI testing.</summary>
    internal static void Unpack8_64_BytePermReference(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth, int requiredBytes)
    {
        Span<byte> pad = stackalloc byte[64];
        if (packed.Length >= 64) packed[..64].CopyTo(pad);
        else { pad.Clear(); packed[..requiredBytes].CopyTo(pad); }

        ref readonly var t = ref s_bitWidthTables64[bitWidth];
        ulong mask = bitWidth == 64 ? ulong.MaxValue : ((1UL << bitWidth) - 1UL);
        Unpack2_64_BytePermRef(pad, t.BytePerm0, t.StraddleBytePerm0, t.NegShift0, t.StraddleShiftLeft0, t.HasByteStraddles, mask, destination.Slice(0, 2));
        Unpack2_64_BytePermRef(pad, t.BytePerm1, t.StraddleBytePerm1, t.NegShift1, t.StraddleShiftLeft1, t.HasByteStraddles, mask, destination.Slice(2, 2));
        Unpack2_64_BytePermRef(pad, t.BytePerm2, t.StraddleBytePerm2, t.NegShift2, t.StraddleShiftLeft2, t.HasByteStraddles, mask, destination.Slice(4, 2));
        Unpack2_64_BytePermRef(pad, t.BytePerm3, t.StraddleBytePerm3, t.NegShift3, t.StraddleShiftLeft3, t.HasByteStraddles, mask, destination.Slice(6, 2));
    }

    private static void Unpack2_64_BytePermRef(
        ReadOnlySpan<byte> pad,
        Vector128<byte> bytePerm,
        Vector128<byte> straddlePerm,
        Vector128<long> negShift,
        Vector128<long> straddleShiftLeft,
        bool hasByteStraddles,
        ulong mask,
        Span<ulong> dst)
    {
        for (int lane = 0; lane < 2; lane++)
        {
            ulong lo = 0;
            ulong hi = 0;
            for (int b = 0; b < 8; b++)
            {
                byte p0 = bytePerm.GetElement(lane * 8 + b);
                if (p0 < 64) lo |= (ulong)pad[p0] << (b * 8);
                byte p1 = straddlePerm.GetElement(lane * 8 + b);
                if (p1 < 64) hi |= (ulong)pad[p1] << (b * 8);
            }
            int ns = (int)negShift.GetElement(lane);
            ulong val = ns < 0 ? (lo >> -ns) : (lo << ns);
            if (hasByteStraddles)
            {
                int sl = (int)straddleShiftLeft.GetElement(lane);
                val |= sl >= 64 ? 0UL : (hi << sl);
            }
            dst[lane] = val & mask;
        }
    }

    /// <summary>
    /// Scalar fallback unpacking 8 64-bit lanes.
    /// </summary>
    /// <param name="packed">The bit-packed input bytes.</param>
    /// <param name="destination">The destination span receiving at least 8 unpacked 64-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 64).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static unsafe void Unpack8_64_Scalar(ReadOnlySpan<byte> packed, Span<ulong> destination, int bitWidth)
    {
        if (bitWidth <= 0 || bitWidth > 64)
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit-width must be between 1 and 64.");

        if (destination.Length < 8)
            throw new ArgumentException("Destination span must have at least 8 elements.", nameof(destination));

        int requiredBytes = (8 * bitWidth + 7) >> 3;
        if (packed.Length < requiredBytes)
            throw new ArgumentException($"Packed buffer too short. Required: {requiredBytes}, Actual: {packed.Length}", nameof(packed));

        ulong mask = bitWidth == 64 ? ulong.MaxValue : ((1UL << bitWidth) - 1UL);
        int bitOffset = 0;

        fixed (byte* pSrc = packed)
        {
            for (int lane = 0; lane < 8; lane++)
            {
                int byteStart = bitOffset >> 3;
                int bitInByte = bitOffset & 7;

                ulong accumulator = 0;
                int bytesLeft = packed.Length - byteStart;
                for (int b = 0; b < 8 && b < bytesLeft; b++)
                {
                    accumulator |= ((ulong)pSrc[byteStart + b]) << (b * 8);
                }

                ulong val = (accumulator >> bitInByte) & mask;
                if (bitInByte + bitWidth > 64 && (byteStart + 8) < packed.Length)
                {
                    ulong high = (ulong)pSrc[byteStart + 8];
                    val |= (high << (64 - bitInByte)) & mask;
                }

                destination[lane] = val;
                bitOffset += bitWidth;
            }
        }
    }

    // =========================================================================
    // 1024-ELEMENT BLOCK UNPACKING
    // =========================================================================

    /// <summary>
    /// Unpacks a FastLanes 1024-element 32-bit block (64 consecutive 16-lane chunks).
    /// </summary>
    /// <param name="packed">The bit-packed input bytes (at least <c>128 * bitWidth</c> bytes).</param>
    /// <param name="destination">The destination span receiving at least 1024 unpacked 32-bit integers.</param>
    /// <param name="bitWidth">The bit-width of each packed value (1 to 32).</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack1024(ReadOnlySpan<byte> packed, Span<uint> destination, int bitWidth)
    {
        if (bitWidth <= 0 || bitWidth > 32)
            throw new ArgumentOutOfRangeException(nameof(bitWidth));

        if (destination.Length < 1024)
            throw new ArgumentException("Destination span must have at least 1024 elements.", nameof(destination));

        int totalRequiredBytes = checked(128 * bitWidth);
        if (packed.Length < totalRequiredBytes)
            throw new ArgumentException($"Packed buffer is too short. Required: {totalRequiredBytes}, Actual: {packed.Length}", nameof(packed));

        int sliceBytes = (16 * bitWidth + 7) >> 3;
        for (int i = 0; i < 64; i++)
        {
            Unpack16(packed.Slice(i * sliceBytes), destination.Slice(i * 16, 16), bitWidth);
        }
    }
}

#pragma warning restore SYSLIB5003
