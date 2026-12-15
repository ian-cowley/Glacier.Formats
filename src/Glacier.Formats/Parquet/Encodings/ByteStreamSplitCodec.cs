namespace Glacier.Formats.Parquet.Encodings;

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// SIMD-accelerated encoder and decoder for Apache Parquet <c>BYTE_STREAM_SPLIT</c> (Encoding ID 9)
/// supporting 4-byte (<c>FLOAT</c>/<c>INT32</c>), 8-byte (<c>DOUBLE</c>/<c>INT64</c>), and arbitrary <c>K</c>-byte <c>FIXED_LEN_BYTE_ARRAY</c> values.
/// </summary>
public static class ByteStreamSplitCodec
{
    private static readonly Vector128<byte> s_shuffle4x4 = Vector128.Create(
        (byte)0, 4, 8, 12,
        1, 5, 9, 13,
        2, 6, 10, 14,
        3, 7, 11, 15);

    /// <summary>
    /// Encodes <paramref name="count"/> interleaved <paramref name="elementByteWidth"/>-byte elements into <paramref name="destination"/>
    /// as <paramref name="elementByteWidth"/> contiguous byte streams.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Encode(ReadOnlySpan<byte> source, int elementByteWidth, int count, Span<byte> destination)
    {
        if (elementByteWidth <= 0) throw new ArgumentOutOfRangeException(nameof(elementByteWidth));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return;

        int totalBytes = checked(elementByteWidth * count);
        if (source.Length < totalBytes) throw new ArgumentException("Source buffer too small.", nameof(source));
        if (destination.Length < totalBytes) throw new ArgumentException("Destination buffer too small.", nameof(destination));

        if (elementByteWidth == 4)
        {
            Encode4(source, count, destination);
            return;
        }

        if (elementByteWidth == 8)
        {
            Encode8(source, count, destination);
            return;
        }

        ref byte srcRef = ref MemoryMarshal.GetReference(source);
        ref byte dstRef = ref MemoryMarshal.GetReference(destination);
        for (int b = 0; b < elementByteWidth; b++)
        {
            int dstBase = b * count;
            for (int i = 0; i < count; i++)
            {
                Unsafe.Add(ref dstRef, dstBase + i) = Unsafe.Add(ref srcRef, i * elementByteWidth + b);
            }
        }
    }

    /// <summary>
    /// Decodes <paramref name="elementByteWidth"/> contiguous byte streams of <paramref name="count"/> elements
    /// back into interleaved fixed-width elements in <paramref name="destination"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Decode(ReadOnlySpan<byte> source, int elementByteWidth, int count, Span<byte> destination)
    {
        if (elementByteWidth <= 0) throw new ArgumentOutOfRangeException(nameof(elementByteWidth));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return;

        int totalBytes = checked(elementByteWidth * count);
        if (source.Length < totalBytes) throw new InvalidDataException($"Truncated BYTE_STREAM_SPLIT payload: expected {totalBytes} bytes, got {source.Length}.");
        if (destination.Length < totalBytes) throw new ArgumentException("Destination buffer too small.", nameof(destination));

        if (elementByteWidth == 4)
        {
            Decode4(source, count, destination);
            return;
        }

        if (elementByteWidth == 8)
        {
            Decode8(source, count, destination);
            return;
        }

        ref byte srcRef = ref MemoryMarshal.GetReference(source);
        ref byte dstRef = ref MemoryMarshal.GetReference(destination);
        for (int i = 0; i < count; i++)
        {
            int dstBase = i * elementByteWidth;
            for (int b = 0; b < elementByteWidth; b++)
            {
                Unsafe.Add(ref dstRef, dstBase + b) = Unsafe.Add(ref srcRef, b * count + i);
            }
        }
    }

    private static void Encode4(ReadOnlySpan<byte> source, int count, Span<byte> destination)
    {
        ref byte src = ref MemoryMarshal.GetReference(source);
        ref byte s0 = ref MemoryMarshal.GetReference(destination);
        ref byte s1 = ref Unsafe.Add(ref s0, count);
        ref byte s2 = ref Unsafe.Add(ref s1, count);
        ref byte s3 = ref Unsafe.Add(ref s2, count);

        int i = 0;
        if (Ssse3.IsSupported && count >= 4)
        {
            Vector128<byte> shuf = s_shuffle4x4;
            int limit = count - 4;
            for (; i <= limit; i += 4)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref src, i * 4));
                Vector128<byte> t = Ssse3.Shuffle(v, shuf);
                Vector128<uint> u = t.AsUInt32();
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref s0, i), u.GetElement(0));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref s1, i), u.GetElement(1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref s2, i), u.GetElement(2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref s3, i), u.GetElement(3));
            }
        }

        for (; i < count; i++)
        {
            int idx = i * 4;
            Unsafe.Add(ref s0, i) = Unsafe.Add(ref src, idx);
            Unsafe.Add(ref s1, i) = Unsafe.Add(ref src, idx + 1);
            Unsafe.Add(ref s2, i) = Unsafe.Add(ref src, idx + 2);
            Unsafe.Add(ref s3, i) = Unsafe.Add(ref src, idx + 3);
        }
    }

    private static void Decode4(ReadOnlySpan<byte> source, int count, Span<byte> destination)
    {
        ref byte s0 = ref MemoryMarshal.GetReference(source);
        ref byte s1 = ref Unsafe.Add(ref s0, count);
        ref byte s2 = ref Unsafe.Add(ref s1, count);
        ref byte s3 = ref Unsafe.Add(ref s2, count);
        ref byte dst = ref MemoryMarshal.GetReference(destination);

        int i = 0;
        if (Sse2.IsSupported && count >= 16)
        {
            int limit = count - 16;
            for (; i <= limit; i += 16)
            {
                Vector128<byte> b0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s0, i));
                Vector128<byte> b1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s1, i));
                Vector128<byte> b2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s2, i));
                Vector128<byte> b3 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s3, i));

                Vector128<byte> u01Lo = Sse2.UnpackLow(b0, b1);
                Vector128<byte> u01Hi = Sse2.UnpackHigh(b0, b1);
                Vector128<byte> u23Lo = Sse2.UnpackLow(b2, b3);
                Vector128<byte> u23Hi = Sse2.UnpackHigh(b2, b3);

                Vector128<ushort> w0 = Sse2.UnpackLow(u01Lo.AsUInt16(), u23Lo.AsUInt16());
                Vector128<ushort> w1 = Sse2.UnpackHigh(u01Lo.AsUInt16(), u23Lo.AsUInt16());
                Vector128<ushort> w2 = Sse2.UnpackLow(u01Hi.AsUInt16(), u23Hi.AsUInt16());
                Vector128<ushort> w3 = Sse2.UnpackHigh(u01Hi.AsUInt16(), u23Hi.AsUInt16());

                w0.AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 4));
                w1.AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 4 + 16));
                w2.AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 4 + 32));
                w3.AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 4 + 48));
            }
        }

        for (; i < count; i++)
        {
            int idx = i * 4;
            Unsafe.Add(ref dst, idx) = Unsafe.Add(ref s0, i);
            Unsafe.Add(ref dst, idx + 1) = Unsafe.Add(ref s1, i);
            Unsafe.Add(ref dst, idx + 2) = Unsafe.Add(ref s2, i);
            Unsafe.Add(ref dst, idx + 3) = Unsafe.Add(ref s3, i);
        }
    }

    private static void Encode8(ReadOnlySpan<byte> source, int count, Span<byte> destination)
    {
        ref byte src = ref MemoryMarshal.GetReference(source);
        ref byte s0 = ref MemoryMarshal.GetReference(destination);
        ref byte s1 = ref Unsafe.Add(ref s0, count);
        ref byte s2 = ref Unsafe.Add(ref s1, count);
        ref byte s3 = ref Unsafe.Add(ref s2, count);
        ref byte s4 = ref Unsafe.Add(ref s3, count);
        ref byte s5 = ref Unsafe.Add(ref s4, count);
        ref byte s6 = ref Unsafe.Add(ref s5, count);
        ref byte s7 = ref Unsafe.Add(ref s6, count);

        for (int i = 0; i < count; i++)
        {
            ulong v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, i * 8));
            Unsafe.Add(ref s0, i) = (byte)v;
            Unsafe.Add(ref s1, i) = (byte)(v >> 8);
            Unsafe.Add(ref s2, i) = (byte)(v >> 16);
            Unsafe.Add(ref s3, i) = (byte)(v >> 24);
            Unsafe.Add(ref s4, i) = (byte)(v >> 32);
            Unsafe.Add(ref s5, i) = (byte)(v >> 40);
            Unsafe.Add(ref s6, i) = (byte)(v >> 48);
            Unsafe.Add(ref s7, i) = (byte)(v >> 56);
        }
    }

    private static void Decode8(ReadOnlySpan<byte> source, int count, Span<byte> destination)
    {
        ref byte s0 = ref MemoryMarshal.GetReference(source);
        ref byte s1 = ref Unsafe.Add(ref s0, count);
        ref byte s2 = ref Unsafe.Add(ref s1, count);
        ref byte s3 = ref Unsafe.Add(ref s2, count);
        ref byte s4 = ref Unsafe.Add(ref s3, count);
        ref byte s5 = ref Unsafe.Add(ref s4, count);
        ref byte s6 = ref Unsafe.Add(ref s5, count);
        ref byte s7 = ref Unsafe.Add(ref s6, count);
        ref byte dst = ref MemoryMarshal.GetReference(destination);

        int i = 0;
        if (Sse2.IsSupported && count >= 16)
        {
            int limit = count - 16;
            for (; i <= limit; i += 16)
            {
                Vector128<byte> b0 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s0, i));
                Vector128<byte> b1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s1, i));
                Vector128<byte> b2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s2, i));
                Vector128<byte> b3 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s3, i));
                Vector128<byte> b4 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s4, i));
                Vector128<byte> b5 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s5, i));
                Vector128<byte> b6 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s6, i));
                Vector128<byte> b7 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s7, i));

                Vector128<ushort> u01L = Sse2.UnpackLow(b0, b1).AsUInt16();
                Vector128<ushort> u01H = Sse2.UnpackHigh(b0, b1).AsUInt16();
                Vector128<ushort> u23L = Sse2.UnpackLow(b2, b3).AsUInt16();
                Vector128<ushort> u23H = Sse2.UnpackHigh(b2, b3).AsUInt16();
                Vector128<ushort> u45L = Sse2.UnpackLow(b4, b5).AsUInt16();
                Vector128<ushort> u45H = Sse2.UnpackHigh(b4, b5).AsUInt16();
                Vector128<ushort> u67L = Sse2.UnpackLow(b6, b7).AsUInt16();
                Vector128<ushort> u67H = Sse2.UnpackHigh(b6, b7).AsUInt16();

                Vector128<uint> q0L = Sse2.UnpackLow(u01L, u23L).AsUInt32();
                Vector128<uint> q0H = Sse2.UnpackHigh(u01L, u23L).AsUInt32();
                Vector128<uint> q1L = Sse2.UnpackLow(u01H, u23H).AsUInt32();
                Vector128<uint> q1H = Sse2.UnpackHigh(u01H, u23H).AsUInt32();

                Vector128<uint> q2L = Sse2.UnpackLow(u45L, u67L).AsUInt32();
                Vector128<uint> q2H = Sse2.UnpackHigh(u45L, u67L).AsUInt32();
                Vector128<uint> q3L = Sse2.UnpackLow(u45H, u67H).AsUInt32();
                Vector128<uint> q3H = Sse2.UnpackHigh(u45H, u67H).AsUInt32();

                Sse2.UnpackLow(q0L, q2L).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8));
                Sse2.UnpackHigh(q0L, q2L).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8 + 16));
                Sse2.UnpackLow(q0H, q2H).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8 + 32));
                Sse2.UnpackHigh(q0H, q2H).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8 + 48));
                Sse2.UnpackLow(q1L, q3L).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8 + 64));
                Sse2.UnpackHigh(q1L, q3L).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8 + 80));
                Sse2.UnpackLow(q1H, q3H).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8 + 96));
                Sse2.UnpackHigh(q1H, q3H).AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, i * 8 + 112));
            }
        }

        for (; i < count; i++)
        {
            ulong v = (ulong)Unsafe.Add(ref s0, i)
                    | ((ulong)Unsafe.Add(ref s1, i) << 8)
                    | ((ulong)Unsafe.Add(ref s2, i) << 16)
                    | ((ulong)Unsafe.Add(ref s3, i) << 24)
                    | ((ulong)Unsafe.Add(ref s4, i) << 32)
                    | ((ulong)Unsafe.Add(ref s5, i) << 40)
                    | ((ulong)Unsafe.Add(ref s6, i) << 48)
                    | ((ulong)Unsafe.Add(ref s7, i) << 56);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, i * 8), v);
        }
    }
}
