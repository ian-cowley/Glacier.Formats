namespace Glacier.Formats.Parquet.Encodings;

using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;

/// <summary>
/// Pure C# encoders and decoders for Apache Parquet <c>DELTA_LENGTH_BYTE_ARRAY</c> (Encoding ID 6)
/// and <c>DELTA_BYTE_ARRAY</c> (Encoding ID 7).
/// </summary>
public static class DeltaByteArrayCodec
{
    /// <summary>Decodes a <c>DELTA_LENGTH_BYTE_ARRAY</c> payload into concatenated bytes and Arrow offsets.</summary>
    internal static void DecodeLengthByteArray(
        ReadOnlySpan<byte> source,
        int valueCount,
        bool hasNulls,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        Span<int> offsets,
        PooledBufferWriter dataWriter)
    {
        int totalRows = defLevels.IsEmpty ? valueCount : defLevels.Length;
        if (valueCount == 0)
        {
            for (int r = 0; r < totalRows; r++)
            {
                offsets[rowCursor + r] = dataWriter.WrittenCount;
            }
            return;
        }

        int[] rentedLens = ArrayPool<int>.Shared.Rent(valueCount);
        try
        {
            Span<int> lengths = rentedLens.AsSpan(0, valueCount);
            int decoded = DeltaBinaryPackedCodec.DecodeInt32(source, lengths, out int payloadOffset);
            if (decoded != valueCount)
            {
                throw new InvalidDataException($"DELTA_LENGTH_BYTE_ARRAY count mismatch: expected {valueCount}, got {decoded}.");
            }

            ReadOnlySpan<byte> bytesPayload = source.Slice(payloadOffset);
            int bytePos = 0;
            int valIdx = 0;

            for (int r = 0; r < totalRows; r++)
            {
                offsets[rowCursor + r] = dataWriter.WrittenCount;
                if (hasNulls && defLevels[r] < maxDefLevel)
                {
                    continue;
                }

                int len = lengths[valIdx++];
                if (len < 0 || (long)bytePos + len > bytesPayload.Length)
                {
                    throw new InvalidDataException($"Invalid DELTA_LENGTH_BYTE_ARRAY element length {len}.");
                }

                if (len > 0)
                {
                    Span<byte> dst = dataWriter.GetSpan(len);
                    bytesPayload.Slice(bytePos, len).CopyTo(dst);
                    dataWriter.Advance(len);
                    bytePos += len;
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rentedLens);
        }
    }

    /// <summary>Decodes a <c>DELTA_BYTE_ARRAY</c> (front-coded prefix+suffix) payload into Arrow offsets + data.</summary>
    internal static void DecodeDeltaByteArray(
        ReadOnlySpan<byte> source,
        int valueCount,
        bool hasNulls,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        Span<int> offsets,
        PooledBufferWriter dataWriter)
    {
        int totalRows = defLevels.IsEmpty ? valueCount : defLevels.Length;
        if (valueCount == 0)
        {
            for (int r = 0; r < totalRows; r++)
            {
                offsets[rowCursor + r] = dataWriter.WrittenCount;
            }
            return;
        }

        int[] rentedPrefix = ArrayPool<int>.Shared.Rent(valueCount);
        int[] rentedSuffix = ArrayPool<int>.Shared.Rent(valueCount);
        try
        {
            Span<int> prefixes = rentedPrefix.AsSpan(0, valueCount);
            Span<int> suffixes = rentedSuffix.AsSpan(0, valueCount);

            int decodedP = DeltaBinaryPackedCodec.DecodeInt32(source, prefixes, out int suffixMetaOffset);
            if (decodedP != valueCount)
            {
                throw new InvalidDataException($"DELTA_BYTE_ARRAY prefix count mismatch: expected {valueCount}, got {decodedP}.");
            }

            int decodedS = DeltaBinaryPackedCodec.DecodeInt32(source.Slice(suffixMetaOffset), suffixes, out int suffixBytesRel);
            if (decodedS != valueCount)
            {
                throw new InvalidDataException($"DELTA_BYTE_ARRAY suffix count mismatch: expected {valueCount}, got {decodedS}.");
            }

            ReadOnlySpan<byte> suffixPayload = source.Slice(suffixMetaOffset + suffixBytesRel);
            int suffixPos = 0;
            int valIdx = 0;
            int prevStart = 0;
            int prevLen = 0;

            for (int r = 0; r < totalRows; r++)
            {
                offsets[rowCursor + r] = dataWriter.WrittenCount;
                if (hasNulls && defLevels[r] < maxDefLevel)
                {
                    continue;
                }

                int prefixLen = prefixes[valIdx];
                int suffixLen = suffixes[valIdx];
                valIdx++;

                if (prefixLen < 0 || prefixLen > prevLen || suffixLen < 0 || (long)suffixPos + suffixLen > suffixPayload.Length)
                {
                    throw new InvalidDataException($"Invalid DELTA_BYTE_ARRAY prefix ({prefixLen}/{prevLen}) or suffix ({suffixLen}) length.");
                }

                int totalLen = checked(prefixLen + suffixLen);
                int curStart = dataWriter.WrittenCount;
                if (totalLen > 0)
                {
                    Span<byte> dst = dataWriter.GetSpan(totalLen);
                    if (prefixLen > 0)
                    {
                        dataWriter.WrittenSpan.Slice(prevStart, prefixLen).CopyTo(dst);
                    }
                    if (suffixLen > 0)
                    {
                        suffixPayload.Slice(suffixPos, suffixLen).CopyTo(dst.Slice(prefixLen, suffixLen));
                        suffixPos += suffixLen;
                    }
                    dataWriter.Advance(totalLen);
                }

                prevStart = curStart;
                prevLen = totalLen;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rentedPrefix);
            ArrayPool<int>.Shared.Return(rentedSuffix);
        }
    }

    /// <summary>Decodes non-null <c>DELTA_BYTE_ARRAY</c> values into fixed-length byte array slots.</summary>
    internal static void DecodeDeltaFixedByteArray(
        ReadOnlySpan<byte> source,
        int valueCount,
        int typeLength,
        bool hasNulls,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        Span<byte> fixedBytes)
    {
        if (valueCount == 0) return;

        int[] rentedPrefix = ArrayPool<int>.Shared.Rent(valueCount);
        int[] rentedSuffix = ArrayPool<int>.Shared.Rent(valueCount);
        byte[] prevBuf = ArrayPool<byte>.Shared.Rent(typeLength);
        try
        {
            Span<int> prefixes = rentedPrefix.AsSpan(0, valueCount);
            Span<int> suffixes = rentedSuffix.AsSpan(0, valueCount);

            DeltaBinaryPackedCodec.DecodeInt32(source, prefixes, out int suffixMetaOffset);
            DeltaBinaryPackedCodec.DecodeInt32(source.Slice(suffixMetaOffset), suffixes, out int suffixBytesRel);

            ReadOnlySpan<byte> suffixPayload = source.Slice(suffixMetaOffset + suffixBytesRel);
            int suffixPos = 0;
            int valIdx = 0;
            int prevLen = 0;
            int totalRows = defLevels.IsEmpty ? valueCount : defLevels.Length;

            for (int r = 0; r < totalRows; r++)
            {
                if (hasNulls && defLevels[r] < maxDefLevel) continue;

                int p = prefixes[valIdx];
                int s = suffixes[valIdx];
                valIdx++;
                if (p < 0 || p > prevLen || s < 0 || p + s != typeLength || (long)suffixPos + s > suffixPayload.Length)
                {
                    throw new InvalidDataException($"Invalid DELTA_BYTE_ARRAY FixedLenByteArray lengths ({p} + {s} != {typeLength}).");
                }

                Span<byte> dst = fixedBytes.Slice((rowCursor + r) * typeLength, typeLength);
                if (p > 0) prevBuf.AsSpan(0, p).CopyTo(dst);
                if (s > 0)
                {
                    suffixPayload.Slice(suffixPos, s).CopyTo(dst.Slice(p, s));
                    suffixPos += s;
                }
                dst.CopyTo(prevBuf);
                prevLen = typeLength;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rentedPrefix);
            ArrayPool<int>.Shared.Return(rentedSuffix);
            ArrayPool<byte>.Shared.Return(prevBuf);
        }
    }

    /// <summary>Encodes non-null variable-length items from <paramref name="col"/> using <c>DELTA_LENGTH_BYTE_ARRAY</c>.</summary>
    internal static void EncodeLengthByteArray(ArrowColumn col, ReadOnlySpan<uint> defLevels, uint maxDefLevel, int nonNullCount, IBufferWriter<byte> writer)
    {
        if (nonNullCount == 0)
        {
            DeltaBinaryPackedCodec.EncodeInt32([], writer);
            return;
        }

        int[] rentedLens = ArrayPool<int>.Shared.Rent(nonNullCount);
        bool allValid = defLevels.IsEmpty || nonNullCount == col.Length;
        try
        {
            Span<int> lengths = rentedLens.AsSpan(0, nonNullCount);
            int outIdx = 0;
            for (int i = 0; i < col.Length; i++)
            {
                if (!allValid && defLevels[i] < maxDefLevel) continue;
                lengths[outIdx++] = col.GetBytes(i).Length;
            }

            DeltaBinaryPackedCodec.EncodeInt32(lengths, writer);

            for (int i = 0; i < col.Length; i++)
            {
                if (!allValid && defLevels[i] < maxDefLevel) continue;
                var bytes = col.GetBytes(i);
                if (!bytes.IsEmpty)
                {
                    Span<byte> dst = writer.GetSpan(bytes.Length);
                    bytes.CopyTo(dst);
                    writer.Advance(bytes.Length);
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rentedLens);
        }
    }

    /// <summary>Encodes non-null variable-length items from <paramref name="col"/> using <c>DELTA_BYTE_ARRAY</c>.</summary>
    internal static void EncodeDeltaByteArray(ArrowColumn col, ReadOnlySpan<uint> defLevels, uint maxDefLevel, int nonNullCount, IBufferWriter<byte> writer)
    {
        if (nonNullCount == 0)
        {
            DeltaBinaryPackedCodec.EncodeInt32([], writer);
            DeltaBinaryPackedCodec.EncodeInt32([], writer);
            return;
        }

        int[] rentedPrefixes = ArrayPool<int>.Shared.Rent(nonNullCount);
        int[] rentedSuffixes = ArrayPool<int>.Shared.Rent(nonNullCount);
        bool allValid = defLevels.IsEmpty || nonNullCount == col.Length;

        try
        {
            Span<int> prefixes = rentedPrefixes.AsSpan(0, nonNullCount);
            Span<int> suffixes = rentedSuffixes.AsSpan(0, nonNullCount);

            ReadOnlySpan<byte> prev = ReadOnlySpan<byte>.Empty;
            int outIdx = 0;
            int totalSuffixBytes = 0;

            for (int i = 0; i < col.Length; i++)
            {
                if (!allValid && defLevels[i] < maxDefLevel) continue;
                ReadOnlySpan<byte> cur = col.GetBytes(i);
                int common = cur.CommonPrefixLength(prev);
                prefixes[outIdx] = common;
                int sufLen = cur.Length - common;
                suffixes[outIdx] = sufLen;
                totalSuffixBytes += sufLen;
                prev = cur;
                outIdx++;
            }

            DeltaBinaryPackedCodec.EncodeInt32(prefixes, writer);
            DeltaBinaryPackedCodec.EncodeInt32(suffixes, writer);

            if (totalSuffixBytes > 0)
            {
                Span<byte> dst = writer.GetSpan(totalSuffixBytes);
                int pos = 0;
                outIdx = 0;
                for (int i = 0; i < col.Length; i++)
                {
                    if (!allValid && defLevels[i] < maxDefLevel) continue;
                    ReadOnlySpan<byte> cur = col.GetBytes(i);
                    int prefixLen = prefixes[outIdx];
                    int sufLen = suffixes[outIdx];
                    outIdx++;
                    if (sufLen > 0)
                    {
                        cur.Slice(prefixLen, sufLen).CopyTo(dst.Slice(pos, sufLen));
                        pos += sufLen;
                    }
                }
                writer.Advance(pos);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rentedPrefixes);
            ArrayPool<int>.Shared.Return(rentedSuffixes);
        }
    }
}
