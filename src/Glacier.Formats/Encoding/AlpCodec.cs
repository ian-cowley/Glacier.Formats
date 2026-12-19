namespace Glacier.Formats.Encoding;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// Lossless SIGMOD 2024 Adaptive Lossless Floating-Point (ALP) codec with <c>FastLanesTransposed1024</c>
/// SIMD bit-packing, <c>ALP-RD</c> split-dictionary fallback for high-entropy floats, uncompressed raw cap,
/// and an embedded <c>O(1)</c> <see cref="AlpZoneMapSummary"/> stream header.
/// </summary>
public static class AlpCodec
{
    /// <summary>Number of floating-point elements per encoded block.</summary>
    public const int BlockSize = FastLanesTransposed1024.BlockSize;

    /// <summary>Exact byte size of the little-endian <c>ALP1</c> stream header.</summary>
    public const int HeaderSize = 26;

    /// <summary>Default anti-OOM element cap enforced by allocating decompress overloads.</summary>
    public const int DefaultMaxElements = 67_108_864;

    private const uint StreamMagic = 0x31504C41u; // "ALP1" little-endian
    private const byte ElementTypeFloat64 = 1;
    private const byte ElementTypeFloat32 = 2;

    private const byte FlagHasAnyFinite = 1 << 0;
    private const byte FlagHasNaN = 1 << 1;
    private const byte FlagHasNonFinite = 1 << 2;
    private const byte ValidFlagMask = FlagHasAnyFinite | FlagHasNaN | FlagHasNonFinite;

    private const byte BlockModeAlp = 0;
    private const byte BlockModeAlpRd = 1;
    private const byte BlockModeRaw = 2;

    private const int MaxExpDouble = 18;
    private const int MaxExpFloat = 10;
    private const int MaxRdDictSize = 8;

    private const int RdDoubleMinRightBits = 48;
    private const int RdDoubleMaxRightBits = 56;
    private const int RdFloatMinRightBits = 20;
    private const int RdFloatMaxRightBits = 26;

    private const int SampleSize = 32;
    private const int MaxFullCandidates = 3;

    // Exact largest integer-representable magnitude strictly below 2^63 in IEEE-754 binary64.
    private const double MaxExactInt64AsDouble = 9223372036854774784.0;
    private const double MinExactInt64AsDouble = -9223372036854774784.0;

    private static readonly double[] Exp10Double =
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9,
        1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18
    ];

    private static readonly double[] InvExp10Double =
    [
        1.0 / 1e0, 1.0 / 1e1, 1.0 / 1e2, 1.0 / 1e3, 1.0 / 1e4,
        1.0 / 1e5, 1.0 / 1e6, 1.0 / 1e7, 1.0 / 1e8, 1.0 / 1e9,
        1.0 / 1e10, 1.0 / 1e11, 1.0 / 1e12, 1.0 / 1e13, 1.0 / 1e14,
        1.0 / 1e15, 1.0 / 1e16, 1.0 / 1e17, 1.0 / 1e18
    ];

    private readonly record struct StreamHeader(
        byte ElementType,
        int ElementCount,
        AlpZoneMapSummary ZoneMap);

    private readonly record struct ExpCandidate(byte E, byte F, int EstimatedBytes);

    /// <summary>Returns a strict upper bound on the encoded byte length for <paramref name="elementCount"/> <see cref="double"/> values.</summary>
    public static int GetMaxCompressedByteCountDoubles(int elementCount)
        => GetMaxCompressedByteCountCore(elementCount, sizeof(double));

    /// <summary>Returns a strict upper bound on the encoded byte length for <paramref name="elementCount"/> <see cref="float"/> values.</summary>
    public static int GetMaxCompressedByteCountFloats(int elementCount)
        => GetMaxCompressedByteCountCore(elementCount, sizeof(float));

    private static int GetMaxCompressedByteCountCore(int elementCount, int elementSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elementCount);
        long blockCount = elementCount == 0 ? 0L : ((long)elementCount + BlockSize - 1L) / BlockSize;
        long total = (long)HeaderSize + blockCount + (long)elementCount * elementSize;
        if (total > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(elementCount), "Maximum compressed byte count exceeds array size limit.");
        }
        return (int)total;
    }

    /// <summary>Reads the embedded <see cref="AlpZoneMapSummary"/> from an <c>ALP1</c> stream header in <c>O(1)</c> time.</summary>
    public static AlpZoneMapSummary ReadZoneMap(ReadOnlySpan<byte> compressed)
        => ReadHeader(compressed).ZoneMap;

    /// <summary>Reads the total element count from an <c>ALP1</c> stream header in <c>O(1)</c> time.</summary>
    public static int ReadElementCount(ReadOnlySpan<byte> compressed)
        => ReadHeader(compressed).ElementCount;

    /// <summary>Compresses <paramref name="source"/> <see cref="double"/> values into a newly allocated <c>ALP1</c> buffer.</summary>
    public static byte[] CompressDoubles(ReadOnlySpan<double> source)
    {
        int maxBytes = GetMaxCompressedByteCountDoubles(source.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = CompressDoubles(source, rented.AsSpan(0, maxBytes));
            byte[] result = new byte[written];
            rented.AsSpan(0, written).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Compresses <paramref name="source"/> <see cref="double"/> values into <paramref name="destination"/>.</summary>
    public static int CompressDoubles(ReadOnlySpan<double> source, Span<byte> destination)
    {
        if (MemoryMarshal.AsBytes(source).Overlaps(destination))
        {
            throw new ArgumentException("Source and destination spans must not overlap.", nameof(destination));
        }
        if (destination.Length < HeaderSize)
        {
            throw new ArgumentException($"Destination buffer must hold at least {HeaderSize} header bytes.", nameof(destination));
        }

        AlpZoneMapSummary summary = AlpZoneMapSummary.ComputeSummary(source);
        WriteHeader(destination, ElementTypeFloat64, source.Length, summary);

        int pos = HeaderSize;
        int offset = 0;

        // Reusable per-block scratch arrays rented once across all blocks.
        long[] ints = ArrayPool<long>.Shared.Rent(BlockSize);
        ulong[] deltas = ArrayPool<ulong>.Shared.Rent(BlockSize);
        uint[] loWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        uint[] hiWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        ushort[] excIdx = ArrayPool<ushort>.Shared.Rent(BlockSize);
        ulong[] excVals = ArrayPool<ulong>.Shared.Rent(BlockSize);
        byte[] rdCodes = ArrayPool<byte>.Shared.Rent(BlockSize);
        uint[] rdCodeWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        ushort[] rdExcIdx = ArrayPool<ushort>.Shared.Rent(BlockSize);
        ushort[] rdExcLeft = ArrayPool<ushort>.Shared.Rent(BlockSize);
        Span<ushort> rdDict = stackalloc ushort[MaxRdDictSize];

        try
        {
            while (offset < source.Length)
            {
                int count = Math.Min(BlockSize, source.Length - offset);
                ReadOnlySpan<ulong> rawBlock = MemoryMarshal.Cast<double, ulong>(source.Slice(offset, count));

                pos += EncodeDoubleBlock(
                    rawBlock,
                    destination.Slice(pos),
                    ints,
                    deltas,
                    loWords,
                    hiWords,
                    excIdx,
                    excVals,
                    rdCodes,
                    rdCodeWords,
                    rdExcIdx,
                    rdExcLeft,
                    rdDict);

                offset += count;
            }
        }
        finally
        {
            ArrayPool<long>.Shared.Return(ints);
            ArrayPool<ulong>.Shared.Return(deltas);
            ArrayPool<uint>.Shared.Return(loWords);
            ArrayPool<uint>.Shared.Return(hiWords);
            ArrayPool<ushort>.Shared.Return(excIdx);
            ArrayPool<ulong>.Shared.Return(excVals);
            ArrayPool<byte>.Shared.Return(rdCodes);
            ArrayPool<uint>.Shared.Return(rdCodeWords);
            ArrayPool<ushort>.Shared.Return(rdExcIdx);
            ArrayPool<ushort>.Shared.Return(rdExcLeft);
        }

        return pos;
    }

    /// <summary>Decompresses an <c>ALP1</c> <see cref="double"/> stream into a newly allocated array.</summary>
    public static double[] DecompressDoubles(ReadOnlySpan<byte> compressed, int maxElements = DefaultMaxElements)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxElements);
        StreamHeader header = ReadHeader(compressed);
        ValidateHeaderForDecode(header, ElementTypeFloat64, compressed.Length, sizeof(double), maxElements);

        if (header.ElementCount == 0)
        {
            if (compressed.Length != HeaderSize)
            {
                throw new InvalidDataException("Unexpected trailing bytes after empty ALP1 stream.");
            }
            return [];
        }

        double[] result = new double[header.ElementCount];
        _ = DecompressDoublesCore(compressed, header, result, useScalarUnpack: false);
        return result;
    }

    /// <summary>Decompresses an <c>ALP1</c> <see cref="double"/> stream into <paramref name="destination"/> using SIMD unpacking.</summary>
    public static int DecompressDoubles(ReadOnlySpan<byte> compressed, Span<double> destination)
    {
        if (compressed.Overlaps(MemoryMarshal.AsBytes(destination)))
        {
            throw new ArgumentException("Source and destination spans must not overlap.", nameof(destination));
        }
        StreamHeader header = ReadHeader(compressed);
        ValidateMinPayloadBytes(header, ElementTypeFloat64, compressed.Length, sizeof(double));
        if (destination.Length < header.ElementCount)
        {
            throw new ArgumentException($"Destination must hold at least {header.ElementCount} elements.", nameof(destination));
        }
        return DecompressDoublesCore(compressed, header, destination, useScalarUnpack: false);
    }

    /// <summary>Decompresses an <c>ALP1</c> <see cref="double"/> stream using the scalar reference unpacker.</summary>
    public static int DecompressDoublesScalar(ReadOnlySpan<byte> compressed, Span<double> destination)
    {
        if (compressed.Overlaps(MemoryMarshal.AsBytes(destination)))
        {
            throw new ArgumentException("Source and destination spans must not overlap.", nameof(destination));
        }
        StreamHeader header = ReadHeader(compressed);
        ValidateMinPayloadBytes(header, ElementTypeFloat64, compressed.Length, sizeof(double));
        if (destination.Length < header.ElementCount)
        {
            throw new ArgumentException($"Destination must hold at least {header.ElementCount} elements.", nameof(destination));
        }
        return DecompressDoublesCore(compressed, header, destination, useScalarUnpack: true);
    }

    /// <summary>Compresses <paramref name="source"/> <see cref="float"/> values into a newly allocated <c>ALP1</c> buffer.</summary>
    public static byte[] CompressFloats(ReadOnlySpan<float> source)
    {
        int maxBytes = GetMaxCompressedByteCountFloats(source.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = CompressFloats(source, rented.AsSpan(0, maxBytes));
            byte[] result = new byte[written];
            rented.AsSpan(0, written).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Compresses <paramref name="source"/> <see cref="float"/> values into <paramref name="destination"/>.</summary>
    public static int CompressFloats(ReadOnlySpan<float> source, Span<byte> destination)
    {
        if (MemoryMarshal.AsBytes(source).Overlaps(destination))
        {
            throw new ArgumentException("Source and destination spans must not overlap.", nameof(destination));
        }
        if (destination.Length < HeaderSize)
        {
            throw new ArgumentException($"Destination buffer must hold at least {HeaderSize} header bytes.", nameof(destination));
        }

        AlpZoneMapSummary summary = AlpZoneMapSummary.ComputeSummary(source);
        WriteHeader(destination, ElementTypeFloat32, source.Length, summary);

        int pos = HeaderSize;
        int offset = 0;

        int[] ints = ArrayPool<int>.Shared.Rent(BlockSize);
        uint[] deltas = ArrayPool<uint>.Shared.Rent(BlockSize);
        ushort[] excIdx = ArrayPool<ushort>.Shared.Rent(BlockSize);
        uint[] excVals = ArrayPool<uint>.Shared.Rent(BlockSize);
        byte[] rdCodes = ArrayPool<byte>.Shared.Rent(BlockSize);
        uint[] rdCodeWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        ushort[] rdExcIdx = ArrayPool<ushort>.Shared.Rent(BlockSize);
        ushort[] rdExcLeft = ArrayPool<ushort>.Shared.Rent(BlockSize);
        Span<ushort> rdDict = stackalloc ushort[MaxRdDictSize];

        try
        {
            while (offset < source.Length)
            {
                int count = Math.Min(BlockSize, source.Length - offset);
                ReadOnlySpan<uint> rawBlock = MemoryMarshal.Cast<float, uint>(source.Slice(offset, count));

                pos += EncodeFloatBlock(
                    rawBlock,
                    destination.Slice(pos),
                    ints,
                    deltas,
                    excIdx,
                    excVals,
                    rdCodes,
                    rdCodeWords,
                    rdExcIdx,
                    rdExcLeft,
                    rdDict);

                offset += count;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ints);
            ArrayPool<uint>.Shared.Return(deltas);
            ArrayPool<ushort>.Shared.Return(excIdx);
            ArrayPool<uint>.Shared.Return(excVals);
            ArrayPool<byte>.Shared.Return(rdCodes);
            ArrayPool<uint>.Shared.Return(rdCodeWords);
            ArrayPool<ushort>.Shared.Return(rdExcIdx);
            ArrayPool<ushort>.Shared.Return(rdExcLeft);
        }

        return pos;
    }

    /// <summary>Decompresses an <c>ALP1</c> <see cref="float"/> stream into a newly allocated array.</summary>
    public static float[] DecompressFloats(ReadOnlySpan<byte> compressed, int maxElements = DefaultMaxElements)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxElements);
        StreamHeader header = ReadHeader(compressed);
        ValidateHeaderForDecode(header, ElementTypeFloat32, compressed.Length, sizeof(float), maxElements);

        if (header.ElementCount == 0)
        {
            if (compressed.Length != HeaderSize)
            {
                throw new InvalidDataException("Unexpected trailing bytes after empty ALP1 stream.");
            }
            return [];
        }

        float[] result = new float[header.ElementCount];
        _ = DecompressFloatsCore(compressed, header, result, useScalarUnpack: false);
        return result;
    }

    /// <summary>Decompresses an <c>ALP1</c> <see cref="float"/> stream into <paramref name="destination"/> using SIMD unpacking.</summary>
    public static int DecompressFloats(ReadOnlySpan<byte> compressed, Span<float> destination)
    {
        if (compressed.Overlaps(MemoryMarshal.AsBytes(destination)))
        {
            throw new ArgumentException("Source and destination spans must not overlap.", nameof(destination));
        }
        StreamHeader header = ReadHeader(compressed);
        ValidateMinPayloadBytes(header, ElementTypeFloat32, compressed.Length, sizeof(float));
        if (destination.Length < header.ElementCount)
        {
            throw new ArgumentException($"Destination must hold at least {header.ElementCount} elements.", nameof(destination));
        }
        return DecompressFloatsCore(compressed, header, destination, useScalarUnpack: false);
    }

    /// <summary>Decompresses an <c>ALP1</c> <see cref="float"/> stream using the scalar reference unpacker.</summary>
    public static int DecompressFloatsScalar(ReadOnlySpan<byte> compressed, Span<float> destination)
    {
        if (compressed.Overlaps(MemoryMarshal.AsBytes(destination)))
        {
            throw new ArgumentException("Source and destination spans must not overlap.", nameof(destination));
        }
        StreamHeader header = ReadHeader(compressed);
        ValidateMinPayloadBytes(header, ElementTypeFloat32, compressed.Length, sizeof(float));
        if (destination.Length < header.ElementCount)
        {
            throw new ArgumentException($"Destination must hold at least {header.ElementCount} elements.", nameof(destination));
        }
        return DecompressFloatsCore(compressed, header, destination, useScalarUnpack: true);
    }

    private static void WriteHeader(Span<byte> dst, byte elementType, int elementCount, AlpZoneMapSummary summary)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), StreamMagic);
        dst[4] = elementType;
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(5, 4), elementCount);

        byte flags = 0;
        if (summary.HasAnyFinite) flags |= FlagHasAnyFinite;
        if (summary.HasNaN) flags |= FlagHasNaN;
        if (summary.HasNonFinite) flags |= FlagHasNonFinite;
        dst[9] = flags;

        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(10, 8), BitConverter.DoubleToUInt64Bits(summary.Min));
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(18, 8), BitConverter.DoubleToUInt64Bits(summary.Max));
    }

    private static StreamHeader ReadHeader(ReadOnlySpan<byte> src)
    {
        if (src.Length < HeaderSize)
        {
            throw new InvalidDataException($"ALP1 stream truncated: {src.Length} bytes < {HeaderSize}-byte header.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0, 4));
        if (magic != StreamMagic)
        {
            throw new InvalidDataException($"Invalid ALP1 stream magic: 0x{magic:X8}.");
        }

        byte elemType = src[4];
        if (elemType != ElementTypeFloat64 && elemType != ElementTypeFloat32)
        {
            throw new InvalidDataException($"Invalid ALP1 element type tag: {elemType}.");
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(5, 4));
        if (count < 0)
        {
            throw new InvalidDataException($"Invalid ALP1 element count: {count}.");
        }

        byte flags = src[9];
        if ((flags & ~ValidFlagMask) != 0)
        {
            throw new InvalidDataException($"Invalid reserved ALP1 header flag bits: 0x{flags:X2}.");
        }

        bool hasAnyFinite = (flags & FlagHasAnyFinite) != 0;
        bool hasNaN = (flags & FlagHasNaN) != 0;
        bool hasNonFinite = (flags & FlagHasNonFinite) != 0;

        if (hasNaN && !hasNonFinite)
        {
            throw new InvalidDataException("Inconsistent ALP1 header flags: HasNaN requires HasNonFinite.");
        }

        ulong minBits = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(10, 8));
        ulong maxBits = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(18, 8));
        double min = BitConverter.UInt64BitsToDouble(minBits);
        double max = BitConverter.UInt64BitsToDouble(maxBits);

        if (!hasAnyFinite)
        {
            if (!double.IsNaN(min) || !double.IsNaN(max))
            {
                throw new InvalidDataException("Inconsistent ALP1 zone-map: expected NaN min/max when HasAnyFinite is clear.");
            }
        }
        else
        {
            if (!double.IsFinite(min) || !double.IsFinite(max))
            {
                throw new InvalidDataException("Inconsistent ALP1 zone-map: finite bounds required when HasAnyFinite is set.");
            }
            if (min > max || (min == 0.0 && max == 0.0 && double.IsNegative(max) && !double.IsNegative(min)))
            {
                throw new InvalidDataException("Inconsistent ALP1 zone-map: min exceeds max.");
            }
        }

        if (count == 0 && (hasAnyFinite || hasNaN || hasNonFinite))
        {
            throw new InvalidDataException("Inconsistent ALP1 header: empty stream cannot set zone-map flags.");
        }
        if (count > 0 && !hasAnyFinite && !hasNonFinite)
        {
            throw new InvalidDataException("Inconsistent ALP1 header: non-empty stream must contain finite or non-finite values.");
        }
        if (elemType == ElementTypeFloat32 && hasAnyFinite)
        {
            if (BitConverter.DoubleToUInt64Bits((double)(float)min) != minBits ||
                BitConverter.DoubleToUInt64Bits((double)(float)max) != maxBits)
            {
                throw new InvalidDataException("Inconsistent ALP1 Float32 zone-map: bounds are not exactly representable as Float32.");
            }
        }

        return new StreamHeader(elemType, count, new AlpZoneMapSummary(min, max, hasAnyFinite, hasNaN, hasNonFinite));
    }

    private static void ValidateMinPayloadBytes(
        StreamHeader header,
        byte expectedType,
        int streamLength,
        int elementSize)
    {
        if (header.ElementType != expectedType)
        {
            throw new InvalidDataException($"Expected ALP1 element type {expectedType}, got {header.ElementType}.");
        }
        if (header.ElementCount > 0)
        {
            long fullBlocks = header.ElementCount / BlockSize;
            long tailCount = header.ElementCount % BlockSize;
            long minPayloadBytes = fullBlocks * (6 + elementSize);
            if (tailCount > 0)
            {
                minPayloadBytes += Math.Min(6 + elementSize, 1 + tailCount * elementSize);
            }
            long available = (long)streamLength - HeaderSize;
            if (available < minPayloadBytes)
            {
                throw new InvalidDataException(
                    $"ALP1 stream truncated before decoding: {available} payload bytes < minimum {minPayloadBytes} bytes for {header.ElementCount} elements.");
            }
        }
    }

    private static void ValidateHeaderForDecode(
        StreamHeader header,
        byte expectedType,
        int streamLength,
        int elementSize,
        int maxElements)
    {
        if (header.ElementType != expectedType)
        {
            throw new InvalidDataException($"Expected ALP1 element type {expectedType}, got {header.ElementType}.");
        }
        if (header.ElementCount > maxElements)
        {
            throw new InvalidDataException($"ALP1 element count {header.ElementCount} exceeds maxElements limit {maxElements}.");
        }
        ValidateMinPayloadBytes(header, expectedType, streamLength, elementSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ReconstructDouble(long q, int e, int f)
        => (double)q * Exp10Double[f] * InvExp10Double[e];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ReconstructFloat(int q, int e, int f)
        => (float)((double)q * Exp10Double[f] * InvExp10Double[e]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetPackedByteCount(int count, int bitWidth)
    {
        if (bitWidth == 0)
        {
            return 0;
        }
        if (count == BlockSize)
        {
            return bitWidth * (BlockSize / 8);
        }
        return (int)(((long)count * bitWidth + 7L) >> 3);
    }

    private static int EncodeDoubleBlock(
        ReadOnlySpan<ulong> rawBlock,
        Span<byte> dst,
        long[] ints,
        ulong[] deltas,
        uint[] loWords,
        uint[] hiWords,
        ushort[] excIdx,
        ulong[] excVals,
        byte[] rdCodes,
        uint[] rdCodeWords,
        ushort[] rdExcIdx,
        ushort[] rdExcLeft,
        Span<ushort> rdDict)
    {
        int count = rawBlock.Length;
        int rawBlockBytes = 1 + count * sizeof(double);

        // 1. Evaluate best ALP candidate (2-stage sampling + top-3 full evaluation).
        bool hasAlp = TryFindBestAlpDouble(rawBlock, out byte bestE, out byte bestF, out int bestAlpBytes, out int bestBitWidth, out long bestMinInt, out int bestExcCount, out bool winnerAlreadyPopulated, ints, excIdx, excVals);

        // 2. Evaluate ALP-RD candidate if ALP does not already beat it decisively.
        bool hasRd = false;
        int bestRdBytes = int.MaxValue;
        byte bestRdRightBits = RdDoubleMinRightBits;
        byte bestRdDictCount = 1;
        int bestRdExcCount = 0;

        if (!hasAlp || bestAlpBytes > (count * sizeof(double)) / 2)
        {
            hasRd = TryFindBestAlpRdDouble(
                rawBlock,
                out bestRdRightBits,
                out bestRdDictCount,
                out bestRdExcCount,
                out bestRdBytes,
                rdDict,
                rdCodes,
                rdExcIdx,
                rdExcLeft);
        }

        int bestMode = BlockModeRaw;
        int winningBytes = rawBlockBytes;

        if (hasAlp && bestAlpBytes < winningBytes)
        {
            bestMode = BlockModeAlp;
            winningBytes = bestAlpBytes;
        }
        if (hasRd && bestRdBytes < winningBytes)
        {
            bestMode = BlockModeAlpRd;
            winningBytes = bestRdBytes;
        }

        if (dst.Length < winningBytes)
        {
            throw new ArgumentException($"Destination buffer too small: need {winningBytes} bytes for block, have {dst.Length}.", nameof(dst));
        }

        if (bestMode == BlockModeRaw)
        {
            dst[0] = BlockModeRaw;
            Span<byte> rawDst = dst.Slice(1, count * sizeof(double));
            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(rawBlock).CopyTo(rawDst);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(rawDst.Slice(i * 8, 8), rawBlock[i]);
                }
            }
            return rawBlockBytes;
        }

        if (bestMode == BlockModeAlp)
        {
            if (!winnerAlreadyPopulated)
            {
                _ = EvaluateAlpDoubleFull(rawBlock, bestE, bestF, ints, excIdx, excVals, out bestMinInt, out bestBitWidth, out bestExcCount);
            }
            for (int i = 0; i < count; i++)
            {
                deltas[i] = unchecked((ulong)ints[i] - (ulong)bestMinInt);
            }

            int pos = 0;
            dst[pos++] = BlockModeAlp;
            dst[pos++] = bestE;
            dst[pos++] = bestF;
            dst[pos++] = (byte)bestBitWidth;
            BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(pos, 8), bestMinInt);
            pos += 8;
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), (ushort)bestExcCount);
            pos += 2;

            int packedBytes = GetPackedByteCount(count, bestBitWidth);
            if (packedBytes > 0)
            {
                if (count == BlockSize)
                {
                    PackFull1024UInt64(deltas.AsSpan(0, BlockSize), dst.Slice(pos, packedBytes), bestBitWidth, loWords, hiWords);
                }
                else
                {
                    PackTightUInt64(deltas.AsSpan(0, count), dst.Slice(pos, packedBytes), bestBitWidth);
                }
                pos += packedBytes;
            }

            for (int i = 0; i < bestExcCount; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), excIdx[i]);
                BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(pos + 2, 8), excVals[i]);
                pos += 10;
            }

            return pos;
        }

        // BlockModeAlpRd
        {
            int leftCodeBits = GetRdLeftCodeBits(bestRdDictCount);
            int leftBytes = GetPackedByteCount(count, leftCodeBits);
            int rightBytes = GetPackedByteCount(count, bestRdRightBits);

            int pos = 0;
            dst[pos++] = BlockModeAlpRd;
            dst[pos++] = bestRdRightBits;
            dst[pos++] = bestRdDictCount;
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), (ushort)bestRdExcCount);
            pos += 2;

            for (int d = 0; d < bestRdDictCount; d++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), rdDict[d]);
                pos += 2;
            }

            if (leftBytes > 0)
            {
                if (count == BlockSize)
                {
                    for (int i = 0; i < BlockSize; i++)
                    {
                        rdCodeWords[i] = rdCodes[i];
                    }
                    FastLanesTransposed1024.Pack1024(rdCodeWords, dst.Slice(pos, leftBytes), leftCodeBits);
                }
                else
                {
                    PackTightByteCodes(rdCodes.AsSpan(0, count), dst.Slice(pos, leftBytes), leftCodeBits);
                }
                pos += leftBytes;
            }

            ulong rightMask = (1UL << bestRdRightBits) - 1UL;
            for (int i = 0; i < count; i++)
            {
                deltas[i] = rawBlock[i] & rightMask;
            }

            if (count == BlockSize)
            {
                PackFull1024UInt64(deltas.AsSpan(0, BlockSize), dst.Slice(pos, rightBytes), bestRdRightBits, loWords, hiWords);
            }
            else
            {
                PackTightUInt64(deltas.AsSpan(0, count), dst.Slice(pos, rightBytes), bestRdRightBits);
            }
            pos += rightBytes;

            for (int i = 0; i < bestRdExcCount; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), rdExcIdx[i]);
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos + 2, 2), rdExcLeft[i]);
                pos += 4;
            }

            return pos;
        }
    }

    private static int EncodeFloatBlock(
        ReadOnlySpan<uint> rawBlock,
        Span<byte> dst,
        int[] ints,
        uint[] deltas,
        ushort[] excIdx,
        uint[] excVals,
        byte[] rdCodes,
        uint[] rdCodeWords,
        ushort[] rdExcIdx,
        ushort[] rdExcLeft,
        Span<ushort> rdDict)
    {
        int count = rawBlock.Length;
        int rawBlockBytes = 1 + count * sizeof(float);

        bool hasAlp = TryFindBestAlpFloat(rawBlock, out byte bestE, out byte bestF, out int bestAlpBytes, out int bestBitWidth, out int bestMinInt, out int bestExcCount, out bool winnerAlreadyPopulated, ints, excIdx, excVals);

        bool hasRd = false;
        int bestRdBytes = int.MaxValue;
        byte bestRdRightBits = RdFloatMinRightBits;
        byte bestRdDictCount = 1;
        int bestRdExcCount = 0;

        if (!hasAlp || bestAlpBytes > (count * sizeof(float)) / 2)
        {
            hasRd = TryFindBestAlpRdFloat(
                rawBlock,
                out bestRdRightBits,
                out bestRdDictCount,
                out bestRdExcCount,
                out bestRdBytes,
                rdDict,
                rdCodes,
                rdExcIdx,
                rdExcLeft);
        }

        int bestMode = BlockModeRaw;
        int winningBytes = rawBlockBytes;

        if (hasAlp && bestAlpBytes < winningBytes)
        {
            bestMode = BlockModeAlp;
            winningBytes = bestAlpBytes;
        }
        if (hasRd && bestRdBytes < winningBytes)
        {
            bestMode = BlockModeAlpRd;
            winningBytes = bestRdBytes;
        }

        if (dst.Length < winningBytes)
        {
            throw new ArgumentException($"Destination buffer too small: need {winningBytes} bytes for block, have {dst.Length}.", nameof(dst));
        }

        if (bestMode == BlockModeRaw)
        {
            dst[0] = BlockModeRaw;
            Span<byte> rawDst = dst.Slice(1, count * sizeof(float));
            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(rawBlock).CopyTo(rawDst);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(rawDst.Slice(i * 4, 4), rawBlock[i]);
                }
            }
            return rawBlockBytes;
        }

        if (bestMode == BlockModeAlp)
        {
            if (!winnerAlreadyPopulated)
            {
                _ = EvaluateAlpFloatFull(rawBlock, bestE, bestF, ints, excIdx, excVals, out bestMinInt, out bestBitWidth, out bestExcCount);
            }
            for (int i = 0; i < count; i++)
            {
                deltas[i] = unchecked((uint)ints[i] - (uint)bestMinInt);
            }

            int pos = 0;
            dst[pos++] = BlockModeAlp;
            dst[pos++] = bestE;
            dst[pos++] = bestF;
            dst[pos++] = (byte)bestBitWidth;
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos, 4), bestMinInt);
            pos += 4;
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), (ushort)bestExcCount);
            pos += 2;

            int packedBytes = GetPackedByteCount(count, bestBitWidth);
            if (packedBytes > 0)
            {
                if (count == BlockSize)
                {
                    FastLanesTransposed1024.Pack1024(deltas.AsSpan(0, BlockSize), dst.Slice(pos, packedBytes), bestBitWidth);
                }
                else
                {
                    PackTightUInt32(deltas.AsSpan(0, count), dst.Slice(pos, packedBytes), bestBitWidth);
                }
                pos += packedBytes;
            }

            for (int i = 0; i < bestExcCount; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), excIdx[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos + 2, 4), excVals[i]);
                pos += 6;
            }

            return pos;
        }

        // BlockModeAlpRd
        {
            int leftCodeBits = GetRdLeftCodeBits(bestRdDictCount);
            int leftBytes = GetPackedByteCount(count, leftCodeBits);
            int rightBytes = GetPackedByteCount(count, bestRdRightBits);

            int pos = 0;
            dst[pos++] = BlockModeAlpRd;
            dst[pos++] = bestRdRightBits;
            dst[pos++] = bestRdDictCount;
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), (ushort)bestRdExcCount);
            pos += 2;

            for (int d = 0; d < bestRdDictCount; d++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), rdDict[d]);
                pos += 2;
            }

            if (leftBytes > 0)
            {
                if (count == BlockSize)
                {
                    for (int i = 0; i < BlockSize; i++)
                    {
                        rdCodeWords[i] = rdCodes[i];
                    }
                    FastLanesTransposed1024.Pack1024(rdCodeWords, dst.Slice(pos, leftBytes), leftCodeBits);
                }
                else
                {
                    PackTightByteCodes(rdCodes.AsSpan(0, count), dst.Slice(pos, leftBytes), leftCodeBits);
                }
                pos += leftBytes;
            }

            uint rightMask = (1u << bestRdRightBits) - 1u;
            for (int i = 0; i < count; i++)
            {
                deltas[i] = rawBlock[i] & rightMask;
            }

            if (count == BlockSize)
            {
                FastLanesTransposed1024.Pack1024(deltas.AsSpan(0, BlockSize), dst.Slice(pos, rightBytes), bestRdRightBits);
            }
            else
            {
                PackTightUInt32(deltas.AsSpan(0, count), dst.Slice(pos, rightBytes), bestRdRightBits);
            }
            pos += rightBytes;

            for (int i = 0; i < bestRdExcCount; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), rdExcIdx[i]);
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos + 2, 2), rdExcLeft[i]);
                pos += 4;
            }

            return pos;
        }
    }

    private static bool TryFindBestAlpDouble(
        ReadOnlySpan<ulong> rawBlock,
        out byte bestE,
        out byte bestF,
        out int bestBytes,
        out int bestBitWidth,
        out long bestMinInt,
        out int bestExcCount,
        out bool winnerAlreadyPopulated,
        long[] ints,
        ushort[] excIdx,
        ulong[] excVals)
    {
        int count = rawBlock.Length;
        int sampleCount = Math.Min(SampleSize, count);
        Span<ulong> sampleBits = stackalloc ulong[sampleCount];
        if (sampleCount == count)
        {
            rawBlock.CopyTo(sampleBits);
        }
        else
        {
            for (int s = 0; s < sampleCount; s++)
            {
                int idx = (int)((long)s * (count - 1) / (sampleCount - 1));
                sampleBits[s] = rawBlock[idx];
            }
        }

        Span<ExpCandidate> top = stackalloc ExpCandidate[MaxFullCandidates];
        int topCount = 0;

        // Always evaluate (0, 0) for integer-valued or constant blocks.
        InsertTopCandidate(top, ref topCount, new ExpCandidate(0, 0, EstimateAlpDoubleBytes(sampleBits, count, 0, 0)));

        for (int e = 1; e <= MaxExpDouble; e++)
        {
            for (int f = 0; f < e; f++)
            {
                int est = EstimateAlpDoubleBytes(sampleBits, count, e, f);
                InsertTopCandidate(top, ref topCount, new ExpCandidate((byte)e, (byte)f, est));
            }
        }

        bestE = 0;
        bestF = 0;
        bestBytes = int.MaxValue;
        bestBitWidth = 64;
        bestMinInt = 0;
        bestExcCount = count;
        int bestCandidateIdx = -1;

        for (int c = 0; c < topCount; c++)
        {
            byte e = top[c].E;
            byte f = top[c].F;
            int bytes = EvaluateAlpDoubleFull(rawBlock, e, f, ints, excIdx, excVals, out long minInt, out int bw, out int exc);
            if (bytes < bestBytes)
            {
                bestBytes = bytes;
                bestE = e;
                bestF = f;
                bestBitWidth = bw;
                bestMinInt = minInt;
                bestExcCount = exc;
                bestCandidateIdx = c;
            }
        }

        winnerAlreadyPopulated = bestCandidateIdx >= 0 && bestCandidateIdx == topCount - 1;
        return bestBytes < 1 + count * sizeof(double);
    }

    private static bool TryFindBestAlpFloat(
        ReadOnlySpan<uint> rawBlock,
        out byte bestE,
        out byte bestF,
        out int bestBytes,
        out int bestBitWidth,
        out int bestMinInt,
        out int bestExcCount,
        out bool winnerAlreadyPopulated,
        int[] ints,
        ushort[] excIdx,
        uint[] excVals)
    {
        int count = rawBlock.Length;
        int sampleCount = Math.Min(SampleSize, count);
        Span<uint> sampleBits = stackalloc uint[sampleCount];
        if (sampleCount == count)
        {
            rawBlock.CopyTo(sampleBits);
        }
        else
        {
            for (int s = 0; s < sampleCount; s++)
            {
                int idx = (int)((long)s * (count - 1) / (sampleCount - 1));
                sampleBits[s] = rawBlock[idx];
            }
        }

        Span<ExpCandidate> top = stackalloc ExpCandidate[MaxFullCandidates];
        int topCount = 0;

        InsertTopCandidate(top, ref topCount, new ExpCandidate(0, 0, EstimateAlpFloatBytes(sampleBits, count, 0, 0)));

        for (int e = 1; e <= MaxExpFloat; e++)
        {
            for (int f = 0; f < e; f++)
            {
                int est = EstimateAlpFloatBytes(sampleBits, count, e, f);
                InsertTopCandidate(top, ref topCount, new ExpCandidate((byte)e, (byte)f, est));
            }
        }

        bestE = 0;
        bestF = 0;
        bestBytes = int.MaxValue;
        bestBitWidth = 32;
        bestMinInt = 0;
        bestExcCount = count;
        int bestCandidateIdx = -1;

        for (int c = 0; c < topCount; c++)
        {
            byte e = top[c].E;
            byte f = top[c].F;
            int bytes = EvaluateAlpFloatFull(rawBlock, e, f, ints, excIdx, excVals, out int minInt, out int bw, out int exc);
            if (bytes < bestBytes)
            {
                bestBytes = bytes;
                bestE = e;
                bestF = f;
                bestBitWidth = bw;
                bestMinInt = minInt;
                bestExcCount = exc;
                bestCandidateIdx = c;
            }
        }

        winnerAlreadyPopulated = bestCandidateIdx >= 0 && bestCandidateIdx == topCount - 1;
        return bestBytes < 1 + count * sizeof(float);
    }

    private static void InsertTopCandidate(Span<ExpCandidate> top, ref int topCount, ExpCandidate candidate)
    {
        if (topCount < top.Length)
        {
            int pos = topCount++;
            while (pos > 0 && candidate.EstimatedBytes < top[pos - 1].EstimatedBytes)
            {
                top[pos] = top[pos - 1];
                pos--;
            }
            top[pos] = candidate;
            return;
        }

        if (candidate.EstimatedBytes >= top[topCount - 1].EstimatedBytes)
        {
            return;
        }

        int insertAt = topCount - 1;
        while (insertAt > 0 && candidate.EstimatedBytes < top[insertAt - 1].EstimatedBytes)
        {
            top[insertAt] = top[insertAt - 1];
            insertAt--;
        }
        top[insertAt] = candidate;
    }

    private static int EstimateAlpDoubleBytes(ReadOnlySpan<ulong> sample, int fullCount, int e, int f)
    {
        bool hasValid = false;
        long min = 0;
        long max = 0;
        int exceptions = 0;

        for (int i = 0; i < sample.Length; i++)
        {
            ulong raw = sample[i];
            if (TryEncodeDouble(raw, e, f, out long q))
            {
                if (!hasValid)
                {
                    min = q;
                    max = q;
                    hasValid = true;
                }
                else
                {
                    if (q < min) min = q;
                    if (q > max) max = q;
                }
            }
            else
            {
                exceptions++;
            }
        }

        int bitWidth = 0;
        if (hasValid)
        {
            ulong maxDelta = unchecked((ulong)max - (ulong)min);
            bitWidth = maxDelta == 0 ? 0 : (64 - BitOperations.LeadingZeroCount(maxDelta));
        }

        int scaledExceptions = (int)((long)exceptions * fullCount / sample.Length);
        return 14 + GetPackedByteCount(fullCount, bitWidth) + scaledExceptions * 10;
    }

    private static int EstimateAlpFloatBytes(ReadOnlySpan<uint> sample, int fullCount, int e, int f)
    {
        bool hasValid = false;
        int min = 0;
        int max = 0;
        int exceptions = 0;

        for (int i = 0; i < sample.Length; i++)
        {
            uint raw = sample[i];
            if (TryEncodeFloat(raw, e, f, out int q))
            {
                if (!hasValid)
                {
                    min = q;
                    max = q;
                    hasValid = true;
                }
                else
                {
                    if (q < min) min = q;
                    if (q > max) max = q;
                }
            }
            else
            {
                exceptions++;
            }
        }

        int bitWidth = 0;
        if (hasValid)
        {
            uint maxDelta = unchecked((uint)max - (uint)min);
            bitWidth = maxDelta == 0 ? 0 : (32 - BitOperations.LeadingZeroCount(maxDelta));
        }

        int scaledExceptions = (int)((long)exceptions * fullCount / sample.Length);
        return 10 + GetPackedByteCount(fullCount, bitWidth) + scaledExceptions * 6;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryEncodeDouble(ulong raw, int e, int f, out long q)
    {
        double v = BitConverter.UInt64BitsToDouble(raw);
        if (!double.IsFinite(v))
        {
            q = 0;
            return false;
        }

        double scaled = v * Exp10Double[e] * InvExp10Double[f];
        if (!double.IsFinite(scaled) || scaled < MinExactInt64AsDouble || scaled > MaxExactInt64AsDouble)
        {
            q = 0;
            return false;
        }

        long rounded = (long)Math.Round(scaled, MidpointRounding.AwayFromZero);
        double reconstructed = ReconstructDouble(rounded, e, f);
        if (BitConverter.DoubleToUInt64Bits(reconstructed) == raw)
        {
            q = rounded;
            return true;
        }

        q = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryEncodeFloat(uint raw, int e, int f, out int q)
    {
        float v = BitConverter.UInt32BitsToSingle(raw);
        if (!float.IsFinite(v))
        {
            q = 0;
            return false;
        }

        double scaled = (double)v * Exp10Double[e] * InvExp10Double[f];
        if (!double.IsFinite(scaled) || scaled < int.MinValue || scaled > int.MaxValue)
        {
            q = 0;
            return false;
        }

        int rounded = (int)Math.Round(scaled, MidpointRounding.AwayFromZero);
        float reconstructed = ReconstructFloat(rounded, e, f);
        if (BitConverter.SingleToUInt32Bits(reconstructed) == raw)
        {
            q = rounded;
            return true;
        }

        q = 0;
        return false;
    }

    private static int EvaluateAlpDoubleFull(
        ReadOnlySpan<ulong> rawBlock,
        int e,
        int f,
        long[] ints,
        ushort[] excIdx,
        ulong[] excVals,
        out long minInt,
        out int bitWidth,
        out int excCount)
    {
        int count = rawBlock.Length;
        bool hasValid = false;
        long min = 0;
        long max = 0;
        int exceptions = 0;

        for (int i = 0; i < count; i++)
        {
            ulong raw = rawBlock[i];
            if (TryEncodeDouble(raw, e, f, out long q))
            {
                ints[i] = q;
                if (!hasValid)
                {
                    min = q;
                    max = q;
                    hasValid = true;
                }
                else
                {
                    if (q < min) min = q;
                    if (q > max) max = q;
                }
            }
            else
            {
                excIdx[exceptions] = (ushort)i;
                excVals[exceptions] = raw;
                exceptions++;
            }
        }

        if (!hasValid)
        {
            min = 0;
            max = 0;
        }

        for (int i = 0; i < exceptions; i++)
        {
            ints[excIdx[i]] = min;
        }

        minInt = min;
        ulong maxDelta = unchecked((ulong)max - (ulong)min);
        bitWidth = maxDelta == 0 ? 0 : (64 - BitOperations.LeadingZeroCount(maxDelta));
        excCount = exceptions;

        return 14 + GetPackedByteCount(count, bitWidth) + exceptions * 10;
    }

    private static int EvaluateAlpFloatFull(
        ReadOnlySpan<uint> rawBlock,
        int e,
        int f,
        int[] ints,
        ushort[] excIdx,
        uint[] excVals,
        out int minInt,
        out int bitWidth,
        out int excCount)
    {
        int count = rawBlock.Length;
        bool hasValid = false;
        int min = 0;
        int max = 0;
        int exceptions = 0;

        for (int i = 0; i < count; i++)
        {
            uint raw = rawBlock[i];
            if (TryEncodeFloat(raw, e, f, out int q))
            {
                ints[i] = q;
                if (!hasValid)
                {
                    min = q;
                    max = q;
                    hasValid = true;
                }
                else
                {
                    if (q < min) min = q;
                    if (q > max) max = q;
                }
            }
            else
            {
                excIdx[exceptions] = (ushort)i;
                excVals[exceptions] = raw;
                exceptions++;
            }
        }

        if (!hasValid)
        {
            min = 0;
            max = 0;
        }

        for (int i = 0; i < exceptions; i++)
        {
            ints[excIdx[i]] = min;
        }

        minInt = min;
        uint maxDelta = unchecked((uint)max - (uint)min);
        bitWidth = maxDelta == 0 ? 0 : (32 - BitOperations.LeadingZeroCount(maxDelta));
        excCount = exceptions;

        return 10 + GetPackedByteCount(count, bitWidth) + exceptions * 6;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetRdLeftCodeBits(int dictCount)
        => dictCount <= 1 ? 0 : (dictCount <= 2 ? 1 : (dictCount <= 4 ? 2 : 3));

    private static bool TryFindBestAlpRdDouble(
        ReadOnlySpan<ulong> rawBlock,
        out byte bestRightBits,
        out byte bestDictCount,
        out int bestExcCount,
        out int bestBytes,
        Span<ushort> bestDict,
        byte[] bestCodes,
        ushort[] bestExcIdx,
        ushort[] bestExcLeft)
    {
        int count = rawBlock.Length;
        bestRightBits = RdDoubleMinRightBits;
        bestDictCount = 1;
        bestExcCount = count;
        bestBytes = int.MaxValue;

        Span<ushort> leftParts = stackalloc ushort[count];
        Span<ushort> tmpDict = stackalloc ushort[MaxRdDictSize];

        for (int rightBits = RdDoubleMinRightBits; rightBits <= RdDoubleMaxRightBits; rightBits++)
        {
            for (int i = 0; i < count; i++)
            {
                leftParts[i] = (ushort)(rawBlock[i] >> rightBits);
            }

            int dictCount = BuildTopLeftDictionary(leftParts, tmpDict, out int exceptions);
            int leftCodeBits = GetRdLeftCodeBits(dictCount);
            int bytes = 5 + dictCount * 2 + GetPackedByteCount(count, leftCodeBits) + GetPackedByteCount(count, rightBits) + exceptions * 4;

            if (bytes < bestBytes)
            {
                bestBytes = bytes;
                bestRightBits = (byte)rightBits;
                bestDictCount = (byte)dictCount;
                bestExcCount = exceptions;
                tmpDict.Slice(0, dictCount).CopyTo(bestDict);
            }
        }

        if (bestBytes >= 1 + count * sizeof(double))
        {
            return false;
        }

        // Fill winning codes and exception lists.
        int excPos = 0;
        for (int i = 0; i < count; i++)
        {
            ushort left = (ushort)(rawBlock[i] >> bestRightBits);
            int match = FindInDict(bestDict.Slice(0, bestDictCount), left);
            if (match >= 0)
            {
                bestCodes[i] = (byte)match;
            }
            else
            {
                bestCodes[i] = 0;
                bestExcIdx[excPos] = (ushort)i;
                bestExcLeft[excPos] = left;
                excPos++;
            }
        }
        bestExcCount = excPos;
        return true;
    }

    private static bool TryFindBestAlpRdFloat(
        ReadOnlySpan<uint> rawBlock,
        out byte bestRightBits,
        out byte bestDictCount,
        out int bestExcCount,
        out int bestBytes,
        Span<ushort> bestDict,
        byte[] bestCodes,
        ushort[] bestExcIdx,
        ushort[] bestExcLeft)
    {
        int count = rawBlock.Length;
        bestRightBits = RdFloatMinRightBits;
        bestDictCount = 1;
        bestExcCount = count;
        bestBytes = int.MaxValue;

        Span<ushort> leftParts = stackalloc ushort[count];
        Span<ushort> tmpDict = stackalloc ushort[MaxRdDictSize];

        for (int rightBits = RdFloatMinRightBits; rightBits <= RdFloatMaxRightBits; rightBits++)
        {
            for (int i = 0; i < count; i++)
            {
                leftParts[i] = (ushort)(rawBlock[i] >> rightBits);
            }

            int dictCount = BuildTopLeftDictionary(leftParts, tmpDict, out int exceptions);
            int leftCodeBits = GetRdLeftCodeBits(dictCount);
            int bytes = 5 + dictCount * 2 + GetPackedByteCount(count, leftCodeBits) + GetPackedByteCount(count, rightBits) + exceptions * 4;

            if (bytes < bestBytes)
            {
                bestBytes = bytes;
                bestRightBits = (byte)rightBits;
                bestDictCount = (byte)dictCount;
                bestExcCount = exceptions;
                tmpDict.Slice(0, dictCount).CopyTo(bestDict);
            }
        }

        if (bestBytes >= 1 + count * sizeof(float))
        {
            return false;
        }

        int excPos = 0;
        for (int i = 0; i < count; i++)
        {
            ushort left = (ushort)(rawBlock[i] >> bestRightBits);
            int match = FindInDict(bestDict.Slice(0, bestDictCount), left);
            if (match >= 0)
            {
                bestCodes[i] = (byte)match;
            }
            else
            {
                bestCodes[i] = 0;
                bestExcIdx[excPos] = (ushort)i;
                bestExcLeft[excPos] = left;
                excPos++;
            }
        }
        bestExcCount = excPos;
        return true;
    }

    private static int BuildTopLeftDictionary(
        ReadOnlySpan<ushort> leftParts,
        Span<ushort> topDict,
        out int exceptions)
    {
        // Track up to 32 distinct frequent candidates via Misra-Gries / exact small table + sort top 8.
        Span<ushort> candKeys = stackalloc ushort[64];
        Span<int> candCounts = stackalloc int[64];
        int unique = 0;

        // First count unique keys exactly up to 64 slots; fall back to sampling if cardinality exceeds 64.
        bool overflow = false;
        for (int i = 0; i < leftParts.Length; i++)
        {
            ushort key = leftParts[i];
            int found = -1;
            for (int k = 0; k < unique; k++)
            {
                if (candKeys[k] == key)
                {
                    found = k;
                    break;
                }
            }

            if (found >= 0)
            {
                candCounts[found]++;
            }
            else if (unique < candKeys.Length)
            {
                candKeys[unique] = key;
                candCounts[unique] = 1;
                unique++;
            }
            else
            {
                overflow = true;
                break;
            }
        }

        if (overflow)
        {
            // High-cardinality block: select top candidates using deterministic stride sampling, then count exact hits.
            unique = 0;
            int step = Math.Max(1, leftParts.Length / 64);
            for (int i = 0; i < leftParts.Length && unique < candKeys.Length; i += step)
            {
                ushort key = leftParts[i];
                bool exists = false;
                for (int k = 0; k < unique; k++)
                {
                    if (candKeys[k] == key)
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                {
                    candKeys[unique] = key;
                    candCounts[unique] = 0;
                    unique++;
                }
            }

            for (int i = 0; i < leftParts.Length; i++)
            {
                ushort key = leftParts[i];
                for (int k = 0; k < unique; k++)
                {
                    if (candKeys[k] == key)
                    {
                        candCounts[k]++;
                        break;
                    }
                }
            }
        }

        int dictCount = Math.Min(MaxRdDictSize, unique);
        int totalCovered = 0;
        for (int d = 0; d < dictCount; d++)
        {
            int bestIdx = d;
            for (int k = d + 1; k < unique; k++)
            {
                if (candCounts[k] > candCounts[bestIdx])
                {
                    bestIdx = k;
                }
            }

            if (bestIdx != d)
            {
                (candKeys[d], candKeys[bestIdx]) = (candKeys[bestIdx], candKeys[d]);
                (candCounts[d], candCounts[bestIdx]) = (candCounts[bestIdx], candCounts[d]);
            }

            topDict[d] = candKeys[d];
            totalCovered += candCounts[d];
        }

        exceptions = leftParts.Length - totalCovered;
        return dictCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindInDict(ReadOnlySpan<ushort> dict, ushort key)
    {
        for (int i = 0; i < dict.Length; i++)
        {
            if (dict[i] == key)
            {
                return i;
            }
        }
        return -1;
    }

    private static int DecompressDoublesCore(
        ReadOnlySpan<byte> compressed,
        StreamHeader header,
        Span<double> destination,
        bool useScalarUnpack)
    {
        int totalCount = header.ElementCount;
        if (totalCount == 0)
        {
            if (compressed.Length != HeaderSize)
            {
                throw new InvalidDataException("Unexpected trailing bytes after empty ALP1 stream.");
            }
            return 0;
        }

        int pos = HeaderSize;
        int outOffset = 0;

        ulong[] unpacked64 = ArrayPool<ulong>.Shared.Rent(BlockSize);
        uint[] loWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        uint[] hiWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        uint[] codeWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        byte[] codes = ArrayPool<byte>.Shared.Rent(BlockSize);
        Span<ushort> dict = stackalloc ushort[MaxRdDictSize];

        try
        {
            while (outOffset < totalCount)
            {
                int count = Math.Min(BlockSize, totalCount - outOffset);
                if (pos >= compressed.Length)
                {
                    throw new InvalidDataException("ALP1 stream truncated before block mode byte.");
                }

                Span<ulong> rawDst = MemoryMarshal.Cast<double, ulong>(destination.Slice(outOffset, count));
                byte mode = compressed[pos++];

                switch (mode)
                {
                    case BlockModeRaw:
                    {
                        int needed = count * sizeof(double);
                        EnsureAvailable(compressed.Length, pos, needed, "raw Float64 block");
                        ReadOnlySpan<byte> srcBytes = compressed.Slice(pos, needed);
                        if (BitConverter.IsLittleEndian)
                        {
                            srcBytes.CopyTo(MemoryMarshal.AsBytes(rawDst));
                        }
                        else
                        {
                            for (int i = 0; i < count; i++)
                            {
                                rawDst[i] = BinaryPrimitives.ReadUInt64LittleEndian(srcBytes.Slice(i * 8, 8));
                            }
                        }
                        pos += needed;
                        break;
                    }
                    case BlockModeAlp:
                    {
                        EnsureAvailable(compressed.Length, pos, 13, "ALP Float64 block header");
                        byte e = compressed[pos++];
                        byte f = compressed[pos++];
                        byte bitWidth = compressed[pos++];
                        long minInt = BinaryPrimitives.ReadInt64LittleEndian(compressed.Slice(pos, 8));
                        pos += 8;
                        ushort excCount = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                        pos += 2;

                        if (e > MaxExpDouble || f > e)
                        {
                            throw new InvalidDataException($"Invalid ALP Float64 exponents (e={e}, f={f}).");
                        }
                        if (bitWidth > 64)
                        {
                            throw new InvalidDataException($"Invalid ALP Float64 bit-width: {bitWidth}.");
                        }
                        if (excCount > count)
                        {
                            throw new InvalidDataException($"Invalid ALP exception count {excCount} for block of {count} elements.");
                        }

                        int packedBytes = GetPackedByteCount(count, bitWidth);
                        EnsureAvailable(compressed.Length, pos, packedBytes, "ALP Float64 packed deltas");

                        if (bitWidth == 0)
                        {
                            unpacked64.AsSpan(0, count).Clear();
                        }
                        else if (count == BlockSize)
                        {
                            UnpackFull1024UInt64(compressed.Slice(pos, packedBytes), unpacked64.AsSpan(0, BlockSize), bitWidth, loWords, hiWords, useScalarUnpack);
                        }
                        else
                        {
                            UnpackTightUInt64(compressed.Slice(pos, packedBytes), unpacked64.AsSpan(0, count), bitWidth);
                        }
                        pos += packedBytes;

                        for (int i = 0; i < count; i++)
                        {
                            long q = unchecked((long)((ulong)minInt + unpacked64[i]));
                            rawDst[i] = BitConverter.DoubleToUInt64Bits(ReconstructDouble(q, e, f));
                        }

                        long excBytes = (long)excCount * 10L;
                        EnsureAvailable(compressed.Length, pos, excBytes, "ALP Float64 exceptions");
                        int prevIdx = -1;
                        for (int i = 0; i < excCount; i++)
                        {
                            ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                            ulong rawVal = BinaryPrimitives.ReadUInt64LittleEndian(compressed.Slice(pos + 2, 8));
                            pos += 10;

                            if (idx >= count || idx <= prevIdx)
                            {
                                throw new InvalidDataException($"Invalid or non-increasing ALP exception index {idx} (prev={prevIdx}, count={count}).");
                            }
                            prevIdx = idx;
                            rawDst[idx] = rawVal;
                        }
                        break;
                    }
                    case BlockModeAlpRd:
                    {
                        EnsureAvailable(compressed.Length, pos, 4, "ALP-RD Float64 block header");
                        byte rightBits = compressed[pos++];
                        byte dictCount = compressed[pos++];
                        ushort excCount = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                        pos += 2;

                        if (rightBits < RdDoubleMinRightBits || rightBits > RdDoubleMaxRightBits)
                        {
                            throw new InvalidDataException($"Invalid ALP-RD Float64 rightBits: {rightBits}.");
                        }
                        if (dictCount < 1 || dictCount > MaxRdDictSize)
                        {
                            throw new InvalidDataException($"Invalid ALP-RD dictionary size: {dictCount}.");
                        }
                        if (excCount > count)
                        {
                            throw new InvalidDataException($"Invalid ALP-RD exception count {excCount} for block of {count} elements.");
                        }

                        int dictBytes = dictCount * 2;
                        EnsureAvailable(compressed.Length, pos, dictBytes, "ALP-RD dictionary");
                        uint maxLeftVal = (1u << (64 - rightBits)) - 1u;
                        for (int d = 0; d < dictCount; d++)
                        {
                            ushort entry = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                            if (entry > maxLeftVal)
                            {
                                throw new InvalidDataException($"ALP-RD Float64 dictionary entry 0x{entry:X4} exceeds {64 - rightBits}-bit left width.");
                            }
                            dict[d] = entry;
                            pos += 2;
                        }

                        int leftCodeBits = GetRdLeftCodeBits(dictCount);
                        int leftBytes = GetPackedByteCount(count, leftCodeBits);
                        EnsureAvailable(compressed.Length, pos, leftBytes, "ALP-RD left codes");

                        if (leftCodeBits == 0)
                        {
                            codes.AsSpan(0, count).Clear();
                        }
                        else if (count == BlockSize)
                        {
                            if (useScalarUnpack)
                            {
                                FastLanesTransposed1024.Unpack1024Scalar(compressed.Slice(pos, leftBytes), codeWords, leftCodeBits);
                            }
                            else
                            {
                                FastLanesTransposed1024.Unpack1024(compressed.Slice(pos, leftBytes), codeWords, leftCodeBits);
                            }
                            for (int i = 0; i < BlockSize; i++)
                            {
                                uint code = codeWords[i];
                                if (code >= dictCount)
                                {
                                    throw new InvalidDataException($"ALP-RD dictionary code {code} exceeds dictionary size {dictCount}.");
                                }
                                codes[i] = (byte)code;
                            }
                        }
                        else
                        {
                            UnpackTightByteCodes(compressed.Slice(pos, leftBytes), codes.AsSpan(0, count), leftCodeBits, dictCount);
                        }
                        pos += leftBytes;

                        int rightBytes = GetPackedByteCount(count, rightBits);
                        EnsureAvailable(compressed.Length, pos, rightBytes, "ALP-RD Float64 right bits");
                        if (count == BlockSize)
                        {
                            UnpackFull1024UInt64(compressed.Slice(pos, rightBytes), unpacked64.AsSpan(0, BlockSize), rightBits, loWords, hiWords, useScalarUnpack);
                        }
                        else
                        {
                            UnpackTightUInt64(compressed.Slice(pos, rightBytes), unpacked64.AsSpan(0, count), rightBits);
                        }
                        pos += rightBytes;

                        for (int i = 0; i < count; i++)
                        {
                            ulong leftVal = dict[codes[i]];
                            rawDst[i] = (leftVal << rightBits) | unpacked64[i];
                        }

                        long excBytes = (long)excCount * 4L;
                        EnsureAvailable(compressed.Length, pos, excBytes, "ALP-RD Float64 exceptions");
                        ulong rightMask = (1UL << rightBits) - 1UL;
                        int prevIdx = -1;
                        for (int i = 0; i < excCount; i++)
                        {
                            ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                            ushort rawLeft = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos + 2, 2));
                            pos += 4;

                            if (idx >= count || idx <= prevIdx)
                            {
                                throw new InvalidDataException($"Invalid or non-increasing ALP-RD exception index {idx} (prev={prevIdx}, count={count}).");
                            }
                            if (rawLeft > maxLeftVal)
                            {
                                throw new InvalidDataException($"ALP-RD Float64 exception left value 0x{rawLeft:X4} exceeds {64 - rightBits}-bit left width.");
                            }
                            prevIdx = idx;
                            rawDst[idx] = ((ulong)rawLeft << rightBits) | (rawDst[idx] & rightMask);
                        }
                        break;
                    }
                    default:
                        throw new InvalidDataException($"Invalid ALP1 block mode: {mode}.");
                }

                outOffset += count;
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(unpacked64);
            ArrayPool<uint>.Shared.Return(loWords);
            ArrayPool<uint>.Shared.Return(hiWords);
            ArrayPool<uint>.Shared.Return(codeWords);
            ArrayPool<byte>.Shared.Return(codes);
        }

        if (pos != compressed.Length)
        {
            throw new InvalidDataException($"Unexpected trailing bytes at end of ALP1 stream: {compressed.Length - pos} bytes.");
        }

        return totalCount;
    }

    private static int DecompressFloatsCore(
        ReadOnlySpan<byte> compressed,
        StreamHeader header,
        Span<float> destination,
        bool useScalarUnpack)
    {
        int totalCount = header.ElementCount;
        if (totalCount == 0)
        {
            if (compressed.Length != HeaderSize)
            {
                throw new InvalidDataException("Unexpected trailing bytes after empty ALP1 stream.");
            }
            return 0;
        }

        int pos = HeaderSize;
        int outOffset = 0;

        uint[] unpacked32 = ArrayPool<uint>.Shared.Rent(BlockSize);
        uint[] codeWords = ArrayPool<uint>.Shared.Rent(BlockSize);
        byte[] codes = ArrayPool<byte>.Shared.Rent(BlockSize);
        Span<ushort> dict = stackalloc ushort[MaxRdDictSize];

        try
        {
            while (outOffset < totalCount)
            {
                int count = Math.Min(BlockSize, totalCount - outOffset);
                if (pos >= compressed.Length)
                {
                    throw new InvalidDataException("ALP1 stream truncated before block mode byte.");
                }

                Span<uint> rawDst = MemoryMarshal.Cast<float, uint>(destination.Slice(outOffset, count));
                byte mode = compressed[pos++];

                switch (mode)
                {
                    case BlockModeRaw:
                    {
                        int needed = count * sizeof(float);
                        EnsureAvailable(compressed.Length, pos, needed, "raw Float32 block");
                        ReadOnlySpan<byte> srcBytes = compressed.Slice(pos, needed);
                        if (BitConverter.IsLittleEndian)
                        {
                            srcBytes.CopyTo(MemoryMarshal.AsBytes(rawDst));
                        }
                        else
                        {
                            for (int i = 0; i < count; i++)
                            {
                                rawDst[i] = BinaryPrimitives.ReadUInt32LittleEndian(srcBytes.Slice(i * 4, 4));
                            }
                        }
                        pos += needed;
                        break;
                    }
                    case BlockModeAlp:
                    {
                        EnsureAvailable(compressed.Length, pos, 9, "ALP Float32 block header");
                        byte e = compressed[pos++];
                        byte f = compressed[pos++];
                        byte bitWidth = compressed[pos++];
                        int minInt = BinaryPrimitives.ReadInt32LittleEndian(compressed.Slice(pos, 4));
                        pos += 4;
                        ushort excCount = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                        pos += 2;

                        if (e > MaxExpFloat || f > e)
                        {
                            throw new InvalidDataException($"Invalid ALP Float32 exponents (e={e}, f={f}).");
                        }
                        if (bitWidth > 32)
                        {
                            throw new InvalidDataException($"Invalid ALP Float32 bit-width: {bitWidth}.");
                        }
                        if (excCount > count)
                        {
                            throw new InvalidDataException($"Invalid ALP exception count {excCount} for block of {count} elements.");
                        }

                        int packedBytes = GetPackedByteCount(count, bitWidth);
                        EnsureAvailable(compressed.Length, pos, packedBytes, "ALP Float32 packed deltas");

                        if (bitWidth == 0)
                        {
                            unpacked32.AsSpan(0, count).Clear();
                        }
                        else if (count == BlockSize)
                        {
                            if (useScalarUnpack)
                            {
                                FastLanesTransposed1024.Unpack1024Scalar(compressed.Slice(pos, packedBytes), unpacked32, bitWidth);
                            }
                            else
                            {
                                FastLanesTransposed1024.Unpack1024(compressed.Slice(pos, packedBytes), unpacked32, bitWidth);
                            }
                        }
                        else
                        {
                            UnpackTightUInt32(compressed.Slice(pos, packedBytes), unpacked32.AsSpan(0, count), bitWidth);
                        }
                        pos += packedBytes;

                        for (int i = 0; i < count; i++)
                        {
                            int q = unchecked((int)((uint)minInt + unpacked32[i]));
                            rawDst[i] = BitConverter.SingleToUInt32Bits(ReconstructFloat(q, e, f));
                        }

                        long excBytes = (long)excCount * 6L;
                        EnsureAvailable(compressed.Length, pos, excBytes, "ALP Float32 exceptions");
                        int prevIdx = -1;
                        for (int i = 0; i < excCount; i++)
                        {
                            ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                            uint rawVal = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(pos + 2, 4));
                            pos += 6;

                            if (idx >= count || idx <= prevIdx)
                            {
                                throw new InvalidDataException($"Invalid or non-increasing ALP exception index {idx} (prev={prevIdx}, count={count}).");
                            }
                            prevIdx = idx;
                            rawDst[idx] = rawVal;
                        }
                        break;
                    }
                    case BlockModeAlpRd:
                    {
                        EnsureAvailable(compressed.Length, pos, 4, "ALP-RD Float32 block header");
                        byte rightBits = compressed[pos++];
                        byte dictCount = compressed[pos++];
                        ushort excCount = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                        pos += 2;

                        if (rightBits < RdFloatMinRightBits || rightBits > RdFloatMaxRightBits)
                        {
                            throw new InvalidDataException($"Invalid ALP-RD Float32 rightBits: {rightBits}.");
                        }
                        if (dictCount < 1 || dictCount > MaxRdDictSize)
                        {
                            throw new InvalidDataException($"Invalid ALP-RD dictionary size: {dictCount}.");
                        }
                        if (excCount > count)
                        {
                            throw new InvalidDataException($"Invalid ALP-RD exception count {excCount} for block of {count} elements.");
                        }

                        int dictBytes = dictCount * 2;
                        EnsureAvailable(compressed.Length, pos, dictBytes, "ALP-RD dictionary");
                        uint maxLeftVal = (1u << (32 - rightBits)) - 1u;
                        for (int d = 0; d < dictCount; d++)
                        {
                            ushort entry = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                            if (entry > maxLeftVal)
                            {
                                throw new InvalidDataException($"ALP-RD Float32 dictionary entry 0x{entry:X4} exceeds {32 - rightBits}-bit left width.");
                            }
                            dict[d] = entry;
                            pos += 2;
                        }

                        int leftCodeBits = GetRdLeftCodeBits(dictCount);
                        int leftBytes = GetPackedByteCount(count, leftCodeBits);
                        EnsureAvailable(compressed.Length, pos, leftBytes, "ALP-RD left codes");

                        if (leftCodeBits == 0)
                        {
                            codes.AsSpan(0, count).Clear();
                        }
                        else if (count == BlockSize)
                        {
                            if (useScalarUnpack)
                            {
                                FastLanesTransposed1024.Unpack1024Scalar(compressed.Slice(pos, leftBytes), codeWords, leftCodeBits);
                            }
                            else
                            {
                                FastLanesTransposed1024.Unpack1024(compressed.Slice(pos, leftBytes), codeWords, leftCodeBits);
                            }
                            for (int i = 0; i < BlockSize; i++)
                            {
                                uint code = codeWords[i];
                                if (code >= dictCount)
                                {
                                    throw new InvalidDataException($"ALP-RD dictionary code {code} exceeds dictionary size {dictCount}.");
                                }
                                codes[i] = (byte)code;
                            }
                        }
                        else
                        {
                            UnpackTightByteCodes(compressed.Slice(pos, leftBytes), codes.AsSpan(0, count), leftCodeBits, dictCount);
                        }
                        pos += leftBytes;

                        int rightBytes = GetPackedByteCount(count, rightBits);
                        EnsureAvailable(compressed.Length, pos, rightBytes, "ALP-RD Float32 right bits");
                        if (count == BlockSize)
                        {
                            if (useScalarUnpack)
                            {
                                FastLanesTransposed1024.Unpack1024Scalar(compressed.Slice(pos, rightBytes), unpacked32, rightBits);
                            }
                            else
                            {
                                FastLanesTransposed1024.Unpack1024(compressed.Slice(pos, rightBytes), unpacked32, rightBits);
                            }
                        }
                        else
                        {
                            UnpackTightUInt32(compressed.Slice(pos, rightBytes), unpacked32.AsSpan(0, count), rightBits);
                        }
                        pos += rightBytes;

                        for (int i = 0; i < count; i++)
                        {
                            uint leftVal = dict[codes[i]];
                            rawDst[i] = (leftVal << rightBits) | unpacked32[i];
                        }

                        long excBytes = (long)excCount * 4L;
                        EnsureAvailable(compressed.Length, pos, excBytes, "ALP-RD Float32 exceptions");
                        uint rightMask = (1u << rightBits) - 1u;
                        int prevIdx = -1;
                        for (int i = 0; i < excCount; i++)
                        {
                            ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos, 2));
                            ushort rawLeft = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(pos + 2, 2));
                            pos += 4;

                            if (idx >= count || idx <= prevIdx)
                            {
                                throw new InvalidDataException($"Invalid or non-increasing ALP-RD exception index {idx} (prev={prevIdx}, count={count}).");
                            }
                            if (rawLeft > maxLeftVal)
                            {
                                throw new InvalidDataException($"ALP-RD Float32 exception left value 0x{rawLeft:X4} exceeds {32 - rightBits}-bit left width.");
                            }
                            prevIdx = idx;
                            rawDst[idx] = ((uint)rawLeft << rightBits) | (rawDst[idx] & rightMask);
                        }
                        break;
                    }
                    default:
                        throw new InvalidDataException($"Invalid ALP1 block mode: {mode}.");
                }

                outOffset += count;
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(unpacked32);
            ArrayPool<uint>.Shared.Return(codeWords);
            ArrayPool<byte>.Shared.Return(codes);
        }

        if (pos != compressed.Length)
        {
            throw new InvalidDataException($"Unexpected trailing bytes at end of ALP1 stream: {compressed.Length - pos} bytes.");
        }

        return totalCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureAvailable(int totalLength, int pos, long needed, string label)
    {
        if (needed < 0 || needed > (long)totalLength - pos)
        {
            throw new InvalidDataException($"ALP1 stream truncated while reading {label}: need {needed} bytes, have {totalLength - pos}.");
        }
    }

    private static void PackFull1024UInt64(
        ReadOnlySpan<ulong> values,
        Span<byte> dst,
        int bitWidth,
        uint[] loWords,
        uint[] hiWords)
    {
        if (bitWidth <= 32)
        {
            for (int i = 0; i < BlockSize; i++)
            {
                loWords[i] = (uint)values[i];
            }
            FastLanesTransposed1024.Pack1024(loWords, dst, bitWidth);
            return;
        }

        for (int i = 0; i < BlockSize; i++)
        {
            ulong v = values[i];
            loWords[i] = (uint)v;
            hiWords[i] = (uint)(v >> 32);
        }

        const int loBytes = 32 * (BlockSize / 8); // 4096 bytes
        FastLanesTransposed1024.Pack1024(loWords, dst.Slice(0, loBytes), 32);
        FastLanesTransposed1024.Pack1024(hiWords, dst.Slice(loBytes), bitWidth - 32);
    }

    private static void UnpackFull1024UInt64(
        ReadOnlySpan<byte> packed,
        Span<ulong> dst,
        int bitWidth,
        uint[] loWords,
        uint[] hiWords,
        bool useScalar)
    {
        if (bitWidth <= 32)
        {
            if (useScalar)
            {
                FastLanesTransposed1024.Unpack1024Scalar(packed, loWords, bitWidth);
            }
            else
            {
                FastLanesTransposed1024.Unpack1024(packed, loWords, bitWidth);
            }
            for (int i = 0; i < BlockSize; i++)
            {
                dst[i] = loWords[i];
            }
            return;
        }

        const int loBytes = 32 * (BlockSize / 8);
        if (useScalar)
        {
            FastLanesTransposed1024.Unpack1024Scalar(packed.Slice(0, loBytes), loWords, 32);
            FastLanesTransposed1024.Unpack1024Scalar(packed.Slice(loBytes), hiWords, bitWidth - 32);
        }
        else
        {
            FastLanesTransposed1024.Unpack1024(packed.Slice(0, loBytes), loWords, 32);
            FastLanesTransposed1024.Unpack1024(packed.Slice(loBytes), hiWords, bitWidth - 32);
        }

        for (int i = 0; i < BlockSize; i++)
        {
            dst[i] = ((ulong)hiWords[i] << 32) | loWords[i];
        }
    }

    private static void PackTightUInt64(ReadOnlySpan<ulong> values, Span<byte> dst, int bitWidth)
    {
        dst.Clear();
        if (bitWidth == 0)
        {
            return;
        }
        if (bitWidth == 64)
        {
            for (int i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(i * 8, 8), values[i]);
            }
            return;
        }

        ulong mask = (1UL << bitWidth) - 1UL;
        int bitPos = 0;
        for (int i = 0; i < values.Length; i++)
        {
            ulong val = values[i] & mask;
            int remaining = bitWidth;
            int srcShift = 0;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitOff = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitOff);
                byte chunkMask = (byte)((1 << take) - 1);
                dst[byteIdx] |= (byte)(((val >> srcShift) & chunkMask) << bitOff);
                bitPos += take;
                srcShift += take;
                remaining -= take;
            }
        }
    }

    private static void UnpackTightUInt64(ReadOnlySpan<byte> packed, Span<ulong> dst, int bitWidth)
    {
        if (bitWidth == 0)
        {
            dst.Clear();
            return;
        }
        if (bitWidth == 64)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                dst[i] = BinaryPrimitives.ReadUInt64LittleEndian(packed.Slice(i * 8, 8));
            }
            return;
        }

        int bitPos = 0;
        for (int i = 0; i < dst.Length; i++)
        {
            ulong val = 0;
            int remaining = bitWidth;
            int dstShift = 0;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitOff = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitOff);
                uint chunkMask = (1u << take) - 1u;
                val |= (ulong)(((uint)packed[byteIdx] >> bitOff) & chunkMask) << dstShift;
                bitPos += take;
                dstShift += take;
                remaining -= take;
            }
            dst[i] = val;
        }
    }

    private static void PackTightUInt32(ReadOnlySpan<uint> values, Span<byte> dst, int bitWidth)
    {
        dst.Clear();
        if (bitWidth == 0)
        {
            return;
        }
        if (bitWidth == 32)
        {
            for (int i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(i * 4, 4), values[i]);
            }
            return;
        }

        uint mask = (1u << bitWidth) - 1u;
        int bitPos = 0;
        for (int i = 0; i < values.Length; i++)
        {
            uint val = values[i] & mask;
            int remaining = bitWidth;
            int srcShift = 0;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitOff = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitOff);
                byte chunkMask = (byte)((1 << take) - 1);
                dst[byteIdx] |= (byte)(((val >> srcShift) & chunkMask) << bitOff);
                bitPos += take;
                srcShift += take;
                remaining -= take;
            }
        }
    }

    private static void UnpackTightUInt32(ReadOnlySpan<byte> packed, Span<uint> dst, int bitWidth)
    {
        if (bitWidth == 0)
        {
            dst.Clear();
            return;
        }
        if (bitWidth == 32)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                dst[i] = BinaryPrimitives.ReadUInt32LittleEndian(packed.Slice(i * 4, 4));
            }
            return;
        }

        int bitPos = 0;
        for (int i = 0; i < dst.Length; i++)
        {
            uint val = 0;
            int remaining = bitWidth;
            int dstShift = 0;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitOff = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitOff);
                uint chunkMask = (1u << take) - 1u;
                val |= (((uint)packed[byteIdx] >> bitOff) & chunkMask) << dstShift;
                bitPos += take;
                dstShift += take;
                remaining -= take;
            }
            dst[i] = val;
        }
    }

    private static void PackTightByteCodes(ReadOnlySpan<byte> codes, Span<byte> dst, int bitWidth)
    {
        dst.Clear();
        if (bitWidth == 0)
        {
            return;
        }

        uint mask = (1u << bitWidth) - 1u;
        int bitPos = 0;
        for (int i = 0; i < codes.Length; i++)
        {
            uint val = codes[i] & mask;
            int remaining = bitWidth;
            int srcShift = 0;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitOff = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitOff);
                byte chunkMask = (byte)((1 << take) - 1);
                dst[byteIdx] |= (byte)(((val >> srcShift) & chunkMask) << bitOff);
                bitPos += take;
                srcShift += take;
                remaining -= take;
            }
        }
    }

    private static void UnpackTightByteCodes(ReadOnlySpan<byte> packed, Span<byte> dst, int bitWidth, int dictCount)
    {
        if (bitWidth == 0)
        {
            dst.Clear();
            return;
        }

        int bitPos = 0;
        for (int i = 0; i < dst.Length; i++)
        {
            uint val = 0;
            int remaining = bitWidth;
            int dstShift = 0;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitOff = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitOff);
                uint chunkMask = (1u << take) - 1u;
                val |= (((uint)packed[byteIdx] >> bitOff) & chunkMask) << dstShift;
                bitPos += take;
                dstShift += take;
                remaining -= take;
            }
            if (val >= dictCount)
            {
                throw new InvalidDataException($"ALP-RD dictionary code {val} exceeds dictionary size {dictCount}.");
            }
            dst[i] = (byte)val;
        }
    }
}
