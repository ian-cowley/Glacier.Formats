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
        /// <summary>Indicates whether any lane crosses a 32-bit word boundary.</summary>
        public readonly bool HasStraddles;

        /// <summary>
        /// Initializes a 32-bit lane unpacking lookup table for <paramref name="bitWidth"/>.
        /// </summary>
        /// <param name="bitWidth">The bit-width (1 to 32).</param>
        public BitWidthTable32(int bitWidth)
        {
            uint mask = bitWidth == 32 ? uint.MaxValue : ((1u << bitWidth) - 1u);
            Span<uint> dwords = stackalloc uint[16];
            Span<uint> shifts = stackalloc uint[16];
            Span<uint> dwordsNext = stackalloc uint[16];
            Span<uint> shiftsLeft = stackalloc uint[16];
            Span<uint> straddleMasks = stackalloc uint[16];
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

            DwordIndices = Vector512.Create(dwords);
            ShiftAmounts = Vector512.Create(shifts);
            DwordIndicesNext = Vector512.Create(dwordsNext);
            ShiftLeftAmounts = Vector512.Create(shiftsLeft);
            StraddleMask = Vector512.Create(straddleMasks);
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
        /// <summary>Indicates whether any lane crosses a 64-bit word boundary.</summary>
        public readonly bool HasStraddles;

        /// <summary>
        /// Initializes a 64-bit lane unpacking lookup table for <paramref name="bitWidth"/>.
        /// </summary>
        /// <param name="bitWidth">The bit-width (1 to 64).</param>
        public BitWidthTable64(int bitWidth)
        {
            ulong mask = bitWidth == 64 ? ulong.MaxValue : ((1UL << bitWidth) - 1UL);
            Span<ulong> qwords = stackalloc ulong[8];
            Span<ulong> shifts = stackalloc ulong[8];
            Span<ulong> qwordsNext = stackalloc ulong[8];
            Span<ulong> shiftsLeft = stackalloc ulong[8];
            Span<ulong> straddleMasks = stackalloc ulong[8];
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

            QwordIndices = Vector512.Create(qwords);
            ShiftAmounts = Vector512.Create(shifts);
            QwordIndicesNext = Vector512.Create(qwordsNext);
            ShiftLeftAmounts = Vector512.Create(shiftsLeft);
            StraddleMask = Vector512.Create(straddleMasks);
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
