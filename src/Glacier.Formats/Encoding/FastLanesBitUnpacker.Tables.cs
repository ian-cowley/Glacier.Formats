namespace Glacier.Formats.Encoding;

using System;
using System.Runtime.Intrinsics;

public sealed partial class FastLanesBitUnpacker
{
    /// <summary>
    /// Precomputed SIMD permutation, shift, and mask vectors for unpacking 16 32-bit lanes at a fixed bit-width.
    /// </summary>
    public readonly struct BitWidthTable32
    {
        /// <summary>Source 32-bit word index for each lane.</summary>
        public readonly Vector512<uint> DwordIndices;
        /// <summary>Logical right shift amount for each lane.</summary>
        public readonly Vector512<uint> ShiftAmounts;
        /// <summary>Next 32-bit word index for lanes straddling a word boundary.</summary>
        public readonly Vector512<uint> DwordIndicesNext;
        /// <summary>Logical left shift amount for straddling high bits.</summary>
        public readonly Vector512<uint> ShiftLeftAmounts;
        /// <summary>Mask isolating straddling high bits from the next word.</summary>
        public readonly Vector512<uint> StraddleMask;
        /// <summary>Bitmask isolating <c>bitWidth</c> low bits per lane.</summary>
        public readonly Vector512<uint> ValueMask;
        /// <summary>AVX2 upper-half (lanes 8..15) dword indices modulo 8.</summary>
        internal readonly Vector256<uint> UpperDwordIndicesMod8;
        /// <summary>AVX2 upper-half (lanes 8..15) next-dword indices modulo 8.</summary>
        internal readonly Vector256<uint> UpperDwordIndicesNextMod8;
        /// <summary>AVX2 mask selecting high 256-bit source for lanes 8..15 primary dwords.</summary>
        internal readonly Vector256<uint> UpperFromHighMask;
        /// <summary>AVX2 mask selecting high 256-bit source for lanes 8..15 straddling dwords.</summary>
        internal readonly Vector256<uint> UpperNextFromHighMask;
        /// <summary>Portable 16-lane source dword indices for scalable SVE gather.</summary>
        internal readonly uint[] DwordIndicesArray;
        /// <summary>Portable 16-lane right shifts for scalable SVE.</summary>
        internal readonly uint[] ShiftAmountsArray;
        /// <summary>Portable 16-lane next dword indices for scalable SVE gather.</summary>
        internal readonly uint[] DwordIndicesNextArray;
        /// <summary>Portable 16-lane left shifts for scalable SVE straddle reconstruction.</summary>
        internal readonly uint[] ShiftLeftAmountsArray;
        /// <summary>Portable 16-lane straddle masks for scalable SVE.</summary>
        internal readonly uint[] StraddleMaskArray;
        /// <summary>ARM64 64-byte TBL permutation masks for lanes 0..3, 4..7, 8..11, 12..15.</summary>
        internal readonly Vector128<byte> BytePerm0;
        internal readonly Vector128<byte> BytePerm1;
        internal readonly Vector128<byte> BytePerm2;
        internal readonly Vector128<byte> BytePerm3;
        /// <summary>ARM64 64-byte TBL 5th-byte straddle permutation masks for lanes 0..3, 4..7, 8..11, 12..15.</summary>
        internal readonly Vector128<byte> StraddleBytePerm0;
        internal readonly Vector128<byte> StraddleBytePerm1;
        internal readonly Vector128<byte> StraddleBytePerm2;
        internal readonly Vector128<byte> StraddleBytePerm3;
        /// <summary>ARM64 negative logical right-shift amounts (<c>-bitInByte</c>) for USHL.</summary>
        internal readonly Vector128<int> NegShift0;
        internal readonly Vector128<int> NegShift1;
        internal readonly Vector128<int> NegShift2;
        internal readonly Vector128<int> NegShift3;
        /// <summary>ARM64 positive left-shift amounts (<c>32 - bitInByte</c>) for 5th-byte straddles.</summary>
        internal readonly Vector128<int> StraddleShiftLeft0;
        internal readonly Vector128<int> StraddleShiftLeft1;
        internal readonly Vector128<int> StraddleShiftLeft2;
        internal readonly Vector128<int> StraddleShiftLeft3;
        /// <summary>Indicates whether any lane spans a 5th byte in the byte-TBL path.</summary>
        internal readonly bool HasByteStraddles;
        /// <summary>Indicates whether any lane crosses a 32-bit word boundary.</summary>
        public readonly bool HasStraddles;

        /// <summary>
        /// Initializes a 32-bit lane unpacking lookup table for <paramref name="bitWidth"/>.
        /// </summary>
        /// <param name="bitWidth">The bit-width (1 to 32).</param>
        public BitWidthTable32(int bitWidth)
        {
            uint mask = bitWidth == 32 ? uint.MaxValue : ((1u << bitWidth) - 1u);
            var dwords = new uint[16];
            var shifts = new uint[16];
            var dwordsNext = new uint[16];
            var shiftsLeft = new uint[16];
            var straddleMasks = new uint[16];
            bool hasStraddles = false;

            for (int i = 0; i < 16; i++)
            {
                int startBit = i * bitWidth;
                int dword = startBit / 32;
                int shift = startBit % 32;

                dwords[i] = (uint)dword;
                shifts[i] = (uint)shift;

                if (shift + bitWidth > 32)
                {
                    hasStraddles = true;
                    dwordsNext[i] = (uint)(dword + 1);
                    shiftsLeft[i] = (uint)(32 - shift);
                    int remainingBits = shift + bitWidth - 32;
                    straddleMasks[i] = ((1u << remainingBits) - 1u) << (32 - shift);
                }
                else
                {
                    dwordsNext[i] = 0;
                    shiftsLeft[i] = 0;
                    straddleMasks[i] = 0;
                }
            }

            DwordIndicesArray = dwords;
            ShiftAmountsArray = shifts;
            DwordIndicesNextArray = dwordsNext;
            ShiftLeftAmountsArray = shiftsLeft;
            StraddleMaskArray = straddleMasks;

            DwordIndices = Vector512.Create((ReadOnlySpan<uint>)dwords);
            ShiftAmounts = Vector512.Create((ReadOnlySpan<uint>)shifts);
            DwordIndicesNext = Vector512.Create((ReadOnlySpan<uint>)dwordsNext);
            ShiftLeftAmounts = Vector512.Create((ReadOnlySpan<uint>)shiftsLeft);
            StraddleMask = Vector512.Create((ReadOnlySpan<uint>)straddleMasks);
            ValueMask = Vector512.Create(mask);
            HasStraddles = hasStraddles;

            Span<uint> upIdx = stackalloc uint[8];
            Span<uint> upIdxNext = stackalloc uint[8];
            Span<uint> upHigh = stackalloc uint[8];
            Span<uint> upNextHigh = stackalloc uint[8];
            for (int j = 0; j < 8; j++)
            {
                uint d = dwords[8 + j];
                uint dn = dwordsNext[8 + j];
                upIdx[j] = d & 7u;
                upIdxNext[j] = dn & 7u;
                upHigh[j] = d >= 8u ? uint.MaxValue : 0u;
                upNextHigh[j] = dn >= 8u ? uint.MaxValue : 0u;
            }
            UpperDwordIndicesMod8 = Vector256.Create(upIdx);
            UpperDwordIndicesNextMod8 = Vector256.Create(upIdxNext);
            UpperFromHighMask = Vector256.Create(upHigh);
            UpperNextFromHighMask = Vector256.Create(upNextHigh);

            Span<byte> bp = stackalloc byte[64];
            Span<byte> sp = stackalloc byte[64];
            Span<int> ns = stackalloc int[16];
            Span<int> sl = stackalloc int[16];
            bp.Fill(0xFF);
            sp.Fill(0xFF);
            bool hasByteStraddles = false;

            for (int i = 0; i < 16; i++)
            {
                int startBit = i * bitWidth;
                int byteStart = startBit >> 3;
                int bitInByte = startBit & 7;

                for (int b = 0; b < 4; b++)
                {
                    int srcIdx = byteStart + b;
                    bp[i * 4 + b] = srcIdx < 64 ? (byte)srcIdx : (byte)0xFF;
                }
                ns[i] = -bitInByte;

                if (bitInByte + bitWidth > 32)
                {
                    hasByteStraddles = true;
                    int fifth = byteStart + 4;
                    sp[i * 4] = fifth < 64 ? (byte)fifth : (byte)0xFF;
                    sl[i] = 32 - bitInByte;
                }
                else
                {
                    sl[i] = 0;
                }
            }

            HasByteStraddles = hasByteStraddles;
            BytePerm0 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(0, 16));
            BytePerm1 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(16, 16));
            BytePerm2 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(32, 16));
            BytePerm3 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(48, 16));
            StraddleBytePerm0 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(0, 16));
            StraddleBytePerm1 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(16, 16));
            StraddleBytePerm2 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(32, 16));
            StraddleBytePerm3 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(48, 16));
            NegShift0 = Vector128.Create((ReadOnlySpan<int>)ns.Slice(0, 4));
            NegShift1 = Vector128.Create((ReadOnlySpan<int>)ns.Slice(4, 4));
            NegShift2 = Vector128.Create((ReadOnlySpan<int>)ns.Slice(8, 4));
            NegShift3 = Vector128.Create((ReadOnlySpan<int>)ns.Slice(12, 4));
            StraddleShiftLeft0 = Vector128.Create((ReadOnlySpan<int>)sl.Slice(0, 4));
            StraddleShiftLeft1 = Vector128.Create((ReadOnlySpan<int>)sl.Slice(4, 4));
            StraddleShiftLeft2 = Vector128.Create((ReadOnlySpan<int>)sl.Slice(8, 4));
            StraddleShiftLeft3 = Vector128.Create((ReadOnlySpan<int>)sl.Slice(12, 4));
        }
    }

    /// <summary>
    /// Precomputed SIMD permutation, shift, and mask vectors for unpacking 8 64-bit lanes at a fixed bit-width.
    /// </summary>
    public readonly struct BitWidthTable64
    {
        /// <summary>Source 64-bit word index for each lane.</summary>
        public readonly Vector512<ulong> QwordIndices;
        /// <summary>Logical right shift amount for each lane.</summary>
        public readonly Vector512<ulong> ShiftAmounts;
        /// <summary>Next 64-bit word index for lanes straddling a word boundary.</summary>
        public readonly Vector512<ulong> QwordIndicesNext;
        /// <summary>Logical left shift amount for straddling high bits.</summary>
        public readonly Vector512<ulong> ShiftLeftAmounts;
        /// <summary>Mask isolating straddling high bits from the next word.</summary>
        public readonly Vector512<ulong> StraddleMask;
        /// <summary>Bitmask isolating <c>bitWidth</c> low bits per lane.</summary>
        public readonly Vector512<ulong> ValueMask;
        /// <summary>AVX2 dword permutation indices for lanes 0..3.</summary>
        internal readonly Vector256<uint> LoDwordIndicesMod8;
        /// <summary>AVX2 dword permutation indices for lanes 4..7.</summary>
        internal readonly Vector256<uint> HiDwordIndicesMod8;
        /// <summary>AVX2 straddling dword permutation indices for lanes 0..3.</summary>
        internal readonly Vector256<uint> LoDwordIndicesNextMod8;
        /// <summary>AVX2 straddling dword permutation indices for lanes 4..7.</summary>
        internal readonly Vector256<uint> HiDwordIndicesNextMod8;
        /// <summary>AVX2 source selector mask for lanes 0..3.</summary>
        internal readonly Vector256<ulong> LoFromHighMask;
        /// <summary>AVX2 source selector mask for lanes 4..7.</summary>
        internal readonly Vector256<ulong> HiFromHighMask;
        /// <summary>AVX2 straddling source selector mask for lanes 0..3.</summary>
        internal readonly Vector256<ulong> LoNextFromHighMask;
        /// <summary>AVX2 straddling source selector mask for lanes 4..7.</summary>
        internal readonly Vector256<ulong> HiNextFromHighMask;
        /// <summary>Portable 8-lane source qword indices for scalable SVE gather.</summary>
        internal readonly ulong[] QwordIndicesArray;
        /// <summary>Portable 8-lane right shifts for scalable SVE.</summary>
        internal readonly ulong[] ShiftAmountsArray;
        /// <summary>Portable 8-lane next qword indices for scalable SVE gather.</summary>
        internal readonly ulong[] QwordIndicesNextArray;
        /// <summary>Portable 8-lane left shifts for scalable SVE straddle reconstruction.</summary>
        internal readonly ulong[] ShiftLeftAmountsArray;
        /// <summary>Portable 8-lane straddle masks for scalable SVE.</summary>
        internal readonly ulong[] StraddleMaskArray;
        /// <summary>ARM64 64-byte TBL permutation masks for lanes 0..1, 2..3, 4..5, 6..7.</summary>
        internal readonly Vector128<byte> BytePerm0;
        internal readonly Vector128<byte> BytePerm1;
        internal readonly Vector128<byte> BytePerm2;
        internal readonly Vector128<byte> BytePerm3;
        /// <summary>ARM64 64-byte TBL 9th-byte straddle permutation masks for lanes 0..1, 2..3, 4..5, 6..7.</summary>
        internal readonly Vector128<byte> StraddleBytePerm0;
        internal readonly Vector128<byte> StraddleBytePerm1;
        internal readonly Vector128<byte> StraddleBytePerm2;
        internal readonly Vector128<byte> StraddleBytePerm3;
        /// <summary>ARM64 negative logical right-shift amounts (<c>-bitInByte</c>) for 64-bit USHL.</summary>
        internal readonly Vector128<long> NegShift0;
        internal readonly Vector128<long> NegShift1;
        internal readonly Vector128<long> NegShift2;
        internal readonly Vector128<long> NegShift3;
        /// <summary>ARM64 positive left-shift amounts (<c>64 - bitInByte</c>) for 9th-byte straddles.</summary>
        internal readonly Vector128<long> StraddleShiftLeft0;
        internal readonly Vector128<long> StraddleShiftLeft1;
        internal readonly Vector128<long> StraddleShiftLeft2;
        internal readonly Vector128<long> StraddleShiftLeft3;
        /// <summary>Indicates whether any lane spans a 9th byte in the byte-TBL path.</summary>
        internal readonly bool HasByteStraddles;
        /// <summary>Indicates whether any lane crosses a 64-bit word boundary.</summary>
        public readonly bool HasStraddles;

        /// <summary>
        /// Initializes a 64-bit lane unpacking lookup table for <paramref name="bitWidth"/>.
        /// </summary>
        /// <param name="bitWidth">The bit-width (1 to 64).</param>
        public BitWidthTable64(int bitWidth)
        {
            ulong mask = bitWidth == 64 ? ulong.MaxValue : ((1UL << bitWidth) - 1UL);
            var qwords = new ulong[8];
            var shifts = new ulong[8];
            var qwordsNext = new ulong[8];
            var shiftsLeft = new ulong[8];
            var straddleMasks = new ulong[8];
            bool hasStraddles = false;

            for (int i = 0; i < 8; i++)
            {
                int startBit = i * bitWidth;
                int qword = startBit / 64;
                int shift = startBit % 64;

                qwords[i] = (ulong)qword;
                shifts[i] = (ulong)shift;

                if (shift + bitWidth > 64)
                {
                    hasStraddles = true;
                    qwordsNext[i] = (ulong)(qword + 1);
                    shiftsLeft[i] = (ulong)(64 - shift);
                    int remainingBits = shift + bitWidth - 64;
                    straddleMasks[i] = ((1UL << remainingBits) - 1UL) << (64 - shift);
                }
                else
                {
                    qwordsNext[i] = 0;
                    shiftsLeft[i] = 0;
                    straddleMasks[i] = 0;
                }
            }

            QwordIndicesArray = qwords;
            ShiftAmountsArray = shifts;
            QwordIndicesNextArray = qwordsNext;
            ShiftLeftAmountsArray = shiftsLeft;
            StraddleMaskArray = straddleMasks;

            QwordIndices = Vector512.Create((ReadOnlySpan<ulong>)qwords);
            ShiftAmounts = Vector512.Create((ReadOnlySpan<ulong>)shifts);
            QwordIndicesNext = Vector512.Create((ReadOnlySpan<ulong>)qwordsNext);
            ShiftLeftAmounts = Vector512.Create((ReadOnlySpan<ulong>)shiftsLeft);
            StraddleMask = Vector512.Create((ReadOnlySpan<ulong>)straddleMasks);
            ValueMask = Vector512.Create(mask);
            HasStraddles = hasStraddles;

            Span<uint> loDw = stackalloc uint[8];
            Span<uint> hiDw = stackalloc uint[8];
            Span<uint> loDwN = stackalloc uint[8];
            Span<uint> hiDwN = stackalloc uint[8];
            Span<ulong> loMask = stackalloc ulong[4];
            Span<ulong> hiMask = stackalloc ulong[4];
            Span<ulong> loNMask = stackalloc ulong[4];
            Span<ulong> hiNMask = stackalloc ulong[4];

            for (int j = 0; j < 4; j++)
            {
                ulong q0 = qwords[j];
                ulong q1 = qwords[4 + j];
                ulong qn0 = qwordsNext[j];
                ulong qn1 = qwordsNext[4 + j];

                uint d0 = (uint)((q0 & 3UL) * 2UL);
                uint d1 = (uint)((q1 & 3UL) * 2UL);
                uint dn0 = (uint)((qn0 & 3UL) * 2UL);
                uint dn1 = (uint)((qn1 & 3UL) * 2UL);

                loDw[j * 2] = d0;
                loDw[j * 2 + 1] = d0 + 1u;
                hiDw[j * 2] = d1;
                hiDw[j * 2 + 1] = d1 + 1u;
                loDwN[j * 2] = dn0;
                loDwN[j * 2 + 1] = dn0 + 1u;
                hiDwN[j * 2] = dn1;
                hiDwN[j * 2 + 1] = dn1 + 1u;

                loMask[j] = q0 >= 4UL ? ulong.MaxValue : 0UL;
                hiMask[j] = q1 >= 4UL ? ulong.MaxValue : 0UL;
                loNMask[j] = qn0 >= 4UL ? ulong.MaxValue : 0UL;
                hiNMask[j] = qn1 >= 4UL ? ulong.MaxValue : 0UL;
            }

            LoDwordIndicesMod8 = Vector256.Create(loDw);
            HiDwordIndicesMod8 = Vector256.Create(hiDw);
            LoDwordIndicesNextMod8 = Vector256.Create(loDwN);
            HiDwordIndicesNextMod8 = Vector256.Create(hiDwN);
            LoFromHighMask = Vector256.Create(loMask);
            HiFromHighMask = Vector256.Create(hiMask);
            LoNextFromHighMask = Vector256.Create(loNMask);
            HiNextFromHighMask = Vector256.Create(hiNMask);

            Span<byte> bp = stackalloc byte[64];
            Span<byte> sp = stackalloc byte[64];
            Span<long> ns = stackalloc long[8];
            Span<long> sl = stackalloc long[8];
            bp.Fill(0xFF);
            sp.Fill(0xFF);
            bool hasByteStraddles = false;

            for (int i = 0; i < 8; i++)
            {
                int startBit = i * bitWidth;
                int byteStart = startBit >> 3;
                int bitInByte = startBit & 7;

                for (int b = 0; b < 8; b++)
                {
                    int srcIdx = byteStart + b;
                    bp[i * 8 + b] = srcIdx < 64 ? (byte)srcIdx : (byte)0xFF;
                }
                ns[i] = -bitInByte;

                if (bitInByte + bitWidth > 64)
                {
                    hasByteStraddles = true;
                    int ninth = byteStart + 8;
                    sp[i * 8] = ninth < 64 ? (byte)ninth : (byte)0xFF;
                    sl[i] = 64 - bitInByte;
                }
                else
                {
                    sl[i] = 0;
                }
            }

            HasByteStraddles = hasByteStraddles;
            BytePerm0 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(0, 16));
            BytePerm1 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(16, 16));
            BytePerm2 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(32, 16));
            BytePerm3 = Vector128.Create((ReadOnlySpan<byte>)bp.Slice(48, 16));
            StraddleBytePerm0 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(0, 16));
            StraddleBytePerm1 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(16, 16));
            StraddleBytePerm2 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(32, 16));
            StraddleBytePerm3 = Vector128.Create((ReadOnlySpan<byte>)sp.Slice(48, 16));
            NegShift0 = Vector128.Create((ReadOnlySpan<long>)ns.Slice(0, 2));
            NegShift1 = Vector128.Create((ReadOnlySpan<long>)ns.Slice(2, 2));
            NegShift2 = Vector128.Create((ReadOnlySpan<long>)ns.Slice(4, 2));
            NegShift3 = Vector128.Create((ReadOnlySpan<long>)ns.Slice(6, 2));
            StraddleShiftLeft0 = Vector128.Create((ReadOnlySpan<long>)sl.Slice(0, 2));
            StraddleShiftLeft1 = Vector128.Create((ReadOnlySpan<long>)sl.Slice(2, 2));
            StraddleShiftLeft2 = Vector128.Create((ReadOnlySpan<long>)sl.Slice(4, 2));
            StraddleShiftLeft3 = Vector128.Create((ReadOnlySpan<long>)sl.Slice(6, 2));
        }
    }

    private static readonly BitWidthTable32[] s_bitWidthTables32 = new BitWidthTable32[33];
    private static readonly BitWidthTable64[] s_bitWidthTables64 = new BitWidthTable64[65];

    static FastLanesBitUnpacker()
    {
        for (int w = 1; w <= 32; w++)
        {
            s_bitWidthTables32[w] = new BitWidthTable32(w);
        }

        for (int w = 1; w <= 64; w++)
        {
            s_bitWidthTables64[w] = new BitWidthTable64(w);
        }
    }
}
