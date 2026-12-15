namespace Glacier.Formats.Parquet.Encodings;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;

/// <summary>
/// Holds decoded entries from a Parquet <see cref="PageType.DictionaryPage"/> and decodes/encodes
/// <see cref="ParquetEncoding.RleDictionary"/> and <see cref="ParquetEncoding.PlainDictionary"/> streams.
/// </summary>
internal sealed class ParquetDictionaryTable
{
    public ParquetType PhysicalType { get; }
    public int FixedWidth { get; }
    public int Count { get; }
    public byte[] FixedData { get; }
    public int[] ByteOffsets { get; }
    public byte[] ByteData { get; }

    private ParquetDictionaryTable(
        ParquetType physicalType,
        int fixedWidth,
        int count,
        byte[] fixedData,
        int[] byteOffsets,
        byte[] byteData)
    {
        PhysicalType = physicalType;
        FixedWidth = fixedWidth;
        Count = count;
        FixedData = fixedData;
        ByteOffsets = byteOffsets;
        ByteData = byteData;
    }

    public static ParquetDictionaryTable Decode(
        ParquetType physicalType,
        int fixedTypeLength,
        int numValues,
        ReadOnlySpan<byte> plainPayload)
    {
        if (numValues < 0)
        {
            throw new InvalidDataException($"Negative Parquet DictionaryPage NumValues ({numValues}).");
        }

        if (physicalType == ParquetType.ByteArray)
        {
            int[] offsets = GC.AllocateUninitializedArray<int>(numValues + 1);
            using var writer = new PooledBufferWriter(Math.Max(numValues * 8, 256));
            int srcOffset = 0;

            for (int i = 0; i < numValues; i++)
            {
                offsets[i] = writer.WrittenCount;
                if (srcOffset + 4 > plainPayload.Length)
                {
                    throw new InvalidDataException("Truncated PLAIN ByteArray length in Parquet DictionaryPage.");
                }
                int len = BinaryPrimitives.ReadInt32LittleEndian(plainPayload.Slice(srcOffset, 4));
                srcOffset += 4;
                if (len < 0 || (long)srcOffset + len > plainPayload.Length)
                {
                    throw new InvalidDataException($"Invalid PLAIN ByteArray length ({len}) in Parquet DictionaryPage.");
                }
                if (len > 0)
                {
                    Span<byte> dst = writer.GetSpan(len);
                    plainPayload.Slice(srcOffset, len).CopyTo(dst);
                    writer.Advance(len);
                    srcOffset += len;
                }
            }
            offsets[numValues] = writer.WrittenCount;
            byte[] data = writer.WrittenCount == 0 ? [] : writer.WrittenSpan.ToArray();
            return new ParquetDictionaryTable(physicalType, 0, numValues, [], offsets, data);
        }

        int width = physicalType switch
        {
            ParquetType.Int32 or ParquetType.Float => 4,
            ParquetType.Int64 or ParquetType.Double => 8,
            ParquetType.Int96 => 12,
            ParquetType.FixedLenByteArray => fixedTypeLength,
            _ => throw new NotSupportedException($"Dictionary decoding not supported for physical type '{physicalType}'.")
        };

        int needed = checked(numValues * width);
        if (plainPayload.Length < needed)
        {
            throw new InvalidDataException($"Truncated Parquet DictionaryPage for {physicalType}: expected {needed} bytes, got {plainPayload.Length}.");
        }

        byte[] fixedBytes = needed == 0 ? [] : plainPayload[..needed].ToArray();
        return new ParquetDictionaryTable(physicalType, width, numValues, fixedBytes, [], []);
    }

    public void DecodeIndices(ReadOnlySpan<byte> rlePayload, int nonNullCount, Span<uint> indices)
    {
        if (nonNullCount == 0) return;

        if (rlePayload.IsEmpty)
        {
            throw new InvalidDataException("Truncated Parquet dictionary-encoded page: missing 1-byte bit-width.");
        }

        int bitWidth = rlePayload[0];
        if ((uint)bitWidth > 32u)
        {
            throw new InvalidDataException($"Invalid Parquet dictionary index bit-width {bitWidth}.");
        }

        if (bitWidth == 0)
        {
            if (Count == 0)
            {
                throw new InvalidDataException("Dictionary page is empty for non-null dictionary-encoded values.");
            }
            indices[..nonNullCount].Clear();
            return;
        }

        int decoded = ParquetRleCodec.Decode(rlePayload[1..], bitWidth, indices[..nonNullCount]);
        if (decoded != nonNullCount)
        {
            throw new InvalidDataException($"Parquet dictionary index count mismatch: expected {nonNullCount}, decoded {decoded}.");
        }

        uint maxAllowed = (uint)Count;
        for (int i = 0; i < nonNullCount; i++)
        {
            if (indices[i] >= maxAllowed)
            {
                throw new InvalidDataException($"Parquet dictionary index {indices[i]} exceeds dictionary size {Count}.");
            }
        }
    }

    public ReadOnlySpan<byte> GetByteArrayEntry(int index)
    {
        int start = ByteOffsets[index];
        int len = ByteOffsets[index + 1] - start;
        return ByteData.AsSpan(start, len);
    }

    public ReadOnlySpan<byte> GetFixedEntry(int index)
    {
        return FixedData.AsSpan(index * FixedWidth, FixedWidth);
    }

    /// <summary>
    /// Attempts to dictionary-encode <paramref name="col"/>. Returns <c>false</c> if cardinality is too high
    /// or unsupported, allowing the caller to fall back cleanly to <c>PLAIN</c>.
    /// </summary>
    internal static bool TryEncode(
        ArrowColumn col,
        ParquetType physicalType,
        int fixedWidth,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        IBufferWriter<byte> dictPageWriter,
        IBufferWriter<byte> indexPageWriter,
        out int dictCount,
        int maxDictEntries = 65536)
    {
        dictCount = 0;
        if (nonNullCount == 0) return false;
        if (physicalType == ParquetType.Boolean) return false;

        bool allValid = defLevels.IsEmpty || nonNullCount == defLevels.Length;

        if (physicalType == ParquetType.ByteArray)
        {
            return TryEncodeByteArray(col, defLevels, maxDefLevel, nonNullCount, allValid, dictPageWriter, indexPageWriter, out dictCount, maxDictEntries);
        }

        int arrowWidth = col.Field.EffectiveByteWidth;
        if (arrowWidth <= 0) return false;

        // Handle Int8/UInt8/Int16/UInt16 widening to Int32 if needed, or direct fixed-width
        bool widenToInt32 = col.Field.DataType.Id is ArrowTypeId.Int8 or ArrowTypeId.UInt8 or ArrowTypeId.Int16 or ArrowTypeId.UInt16;
        int targetWidth = widenToInt32 ? 4 : arrowWidth;
        if (targetWidth != fixedWidth) return false;

        if (targetWidth == 4)
        {
            return TryEncodeInt32Keys(col, defLevels, maxDefLevel, nonNullCount, allValid, widenToInt32, dictPageWriter, indexPageWriter, out dictCount, maxDictEntries);
        }
        if (targetWidth == 8)
        {
            return TryEncodeInt64Keys(col, defLevels, maxDefLevel, nonNullCount, allValid, dictPageWriter, indexPageWriter, out dictCount, maxDictEntries);
        }

        // Generic FixedLenByteArray (e.g., Decimal128 / FixedSizeBinary)
        return TryEncodeFixedBytes(col, targetWidth, defLevels, maxDefLevel, nonNullCount, allValid, dictPageWriter, indexPageWriter, out dictCount, maxDictEntries);
    }

    private static bool TryEncodeInt32Keys(
        ArrowColumn col,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        bool allValid,
        bool widenFromNarrow,
        IBufferWriter<byte> dictPageWriter,
        IBufferWriter<byte> indexPageWriter,
        out int dictCount,
        int maxDictEntries)
    {
        var map = new Dictionary<int, uint>(Math.Min(nonNullCount, 256));
        var uniques = new List<int>(Math.Min(nonNullCount, 256));
        uint[] indices = ArrayPool<uint>.Shared.Rent(nonNullCount);

        try
        {
            ReadOnlySpan<byte> raw = col.DataBuffer.Span;
            int valIdx = 0;

            for (int r = 0; r < col.Length; r++)
            {
                if (!allValid && defLevels[r] < maxDefLevel) continue;

                int val = widenFromNarrow
                    ? ReadNarrowAsInt32(col.Field.DataType.Id, raw, r)
                    : BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(r * 4, 4));

                if (!map.TryGetValue(val, out uint id))
                {
                    if (uniques.Count >= maxDictEntries || (nonNullCount >= 64 && uniques.Count > (nonNullCount * 7) / 10))
                    {
                        dictCount = 0;
                        return false;
                    }
                    id = (uint)uniques.Count;
                    map[val] = id;
                    uniques.Add(val);
                }

                indices[valIdx++] = id;
            }

            dictCount = uniques.Count;
            Span<byte> dictDst = dictPageWriter.GetSpan(checked(dictCount * 4));
            for (int i = 0; i < dictCount; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(dictDst.Slice(i * 4, 4), uniques[i]);
            }
            dictPageWriter.Advance(dictCount * 4);

            WriteDictionaryIndices(indices.AsSpan(0, nonNullCount), dictCount, indexPageWriter);
            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(indices);
        }
    }

    private static bool TryEncodeInt64Keys(
        ArrowColumn col,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        bool allValid,
        IBufferWriter<byte> dictPageWriter,
        IBufferWriter<byte> indexPageWriter,
        out int dictCount,
        int maxDictEntries)
    {
        var map = new Dictionary<long, uint>(Math.Min(nonNullCount, 256));
        var uniques = new List<long>(Math.Min(nonNullCount, 256));
        uint[] indices = ArrayPool<uint>.Shared.Rent(nonNullCount);

        try
        {
            ReadOnlySpan<byte> raw = col.DataBuffer.Span;
            int valIdx = 0;

            for (int r = 0; r < col.Length; r++)
            {
                if (!allValid && defLevels[r] < maxDefLevel) continue;

                long val = BinaryPrimitives.ReadInt64LittleEndian(raw.Slice(r * 8, 8));
                if (!map.TryGetValue(val, out uint id))
                {
                    if (uniques.Count >= maxDictEntries || (nonNullCount >= 64 && uniques.Count > (nonNullCount * 7) / 10))
                    {
                        dictCount = 0;
                        return false;
                    }
                    id = (uint)uniques.Count;
                    map[val] = id;
                    uniques.Add(val);
                }

                indices[valIdx++] = id;
            }

            dictCount = uniques.Count;
            Span<byte> dictDst = dictPageWriter.GetSpan(checked(dictCount * 8));
            for (int i = 0; i < dictCount; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(dictDst.Slice(i * 8, 8), uniques[i]);
            }
            dictPageWriter.Advance(dictCount * 8);

            WriteDictionaryIndices(indices.AsSpan(0, nonNullCount), dictCount, indexPageWriter);
            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(indices);
        }
    }

    private static bool TryEncodeFixedBytes(
        ArrowColumn col,
        int width,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        bool allValid,
        IBufferWriter<byte> dictPageWriter,
        IBufferWriter<byte> indexPageWriter,
        out int dictCount,
        int maxDictEntries)
    {
        var map = new Dictionary<ByteSliceKey, uint>(Math.Min(nonNullCount, 256));
        var uniques = new List<byte[]>(Math.Min(nonNullCount, 256));
        uint[] indices = ArrayPool<uint>.Shared.Rent(nonNullCount);

        try
        {
            byte[] fullData = col.DataBuffer.ToArray();
            int valIdx = 0;

            for (int r = 0; r < col.Length; r++)
            {
                if (!allValid && defLevels[r] < maxDefLevel) continue;

                var key = new ByteSliceKey(fullData, r * width, width);
                if (!map.TryGetValue(key, out uint id))
                {
                    if (uniques.Count >= maxDictEntries || (nonNullCount >= 64 && uniques.Count > (nonNullCount * 7) / 10))
                    {
                        dictCount = 0;
                        return false;
                    }
                    byte[] copy = fullData.AsSpan(r * width, width).ToArray();
                    id = (uint)uniques.Count;
                    map[new ByteSliceKey(copy, 0, width)] = id;
                    uniques.Add(copy);
                }
                indices[valIdx++] = id;
            }

            dictCount = uniques.Count;
            Span<byte> dictDst = dictPageWriter.GetSpan(checked(dictCount * width));
            for (int i = 0; i < dictCount; i++)
            {
                uniques[i].AsSpan().CopyTo(dictDst.Slice(i * width, width));
            }
            dictPageWriter.Advance(dictCount * width);

            WriteDictionaryIndices(indices.AsSpan(0, nonNullCount), dictCount, indexPageWriter);
            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(indices);
        }
    }

    private static bool TryEncodeByteArray(
        ArrowColumn col,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        bool allValid,
        IBufferWriter<byte> dictPageWriter,
        IBufferWriter<byte> indexPageWriter,
        out int dictCount,
        int maxDictEntries)
    {
        var map = new Dictionary<ByteSliceKey, uint>(Math.Min(nonNullCount, 256));
        var uniques = new List<byte[]>(Math.Min(nonNullCount, 256));
        uint[] indices = ArrayPool<uint>.Shared.Rent(nonNullCount);

        try
        {
            byte[] backing = col.DataBuffer.IsEmpty ? [] : col.DataBuffer.ToArray();
            ReadOnlySpan<int> offsets = col.OffsetsBuffer.IsEmpty
                ? ReadOnlySpan<int>.Empty
                : MemoryMarshal.Cast<byte, int>(col.OffsetsBuffer.Span);

            int valIdx = 0;
            for (int r = 0; r < col.Length; r++)
            {
                if (!allValid && defLevels[r] < maxDefLevel) continue;

                int start = offsets.IsEmpty ? 0 : offsets[r];
                int len = offsets.IsEmpty ? 0 : offsets[r + 1] - start;
                var key = new ByteSliceKey(backing, start, len);

                if (!map.TryGetValue(key, out uint id))
                {
                    if (uniques.Count >= maxDictEntries || (nonNullCount >= 64 && uniques.Count > (nonNullCount * 7) / 10))
                    {
                        dictCount = 0;
                        return false;
                    }

                    byte[] copy = len == 0 ? [] : backing.AsSpan(start, len).ToArray();
                    id = (uint)uniques.Count;
                    map[new ByteSliceKey(copy, 0, len)] = id;
                    uniques.Add(copy);
                }

                indices[valIdx++] = id;
            }

            dictCount = uniques.Count;
            for (int i = 0; i < dictCount; i++)
            {
                byte[] entry = uniques[i];
                Span<byte> dst = dictPageWriter.GetSpan(4 + entry.Length);
                BinaryPrimitives.WriteInt32LittleEndian(dst[..4], entry.Length);
                if (entry.Length > 0) entry.AsSpan().CopyTo(dst[4..]);
                dictPageWriter.Advance(4 + entry.Length);
            }

            WriteDictionaryIndices(indices.AsSpan(0, nonNullCount), dictCount, indexPageWriter);
            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(indices);
        }
    }

    private static void WriteDictionaryIndices(ReadOnlySpan<uint> indices, int dictCount, IBufferWriter<byte> writer)
    {
        int bitWidth = dictCount <= 1 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)(dictCount - 1));
        Span<byte> bwByte = writer.GetSpan(1);
        bwByte[0] = (byte)bitWidth;
        writer.Advance(1);

        if (bitWidth == 0 || indices.IsEmpty) return;

        int maxLen = ParquetRleCodec.GetMaxEncodedLength(indices.Length, bitWidth);
        Span<byte> rleDst = writer.GetSpan(maxLen);
        int written = ParquetRleCodec.Encode(indices, bitWidth, rleDst);
        writer.Advance(written);
    }

    private static int ReadNarrowAsInt32(ArrowTypeId id, ReadOnlySpan<byte> raw, int row) => id switch
    {
        ArrowTypeId.Int8 => unchecked((sbyte)raw[row]),
        ArrowTypeId.UInt8 => raw[row],
        ArrowTypeId.Int16 => BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(row * 2, 2)),
        ArrowTypeId.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(row * 2, 2)),
        _ => BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(row * 4, 4))
    };

    private readonly struct ByteSliceKey : IEquatable<ByteSliceKey>
    {
        private readonly byte[] _buffer;
        private readonly int _offset;
        private readonly int _length;
        private readonly int _hash;

        public ByteSliceKey(byte[] buffer, int offset, int length)
        {
            _buffer = buffer;
            _offset = offset;
            _length = length;
            var hc = new HashCode();
            hc.AddBytes(buffer.AsSpan(offset, length));
            _hash = hc.ToHashCode();
        }

        public bool Equals(ByteSliceKey other)
            => _length == other._length && _buffer.AsSpan(_offset, _length).SequenceEqual(other._buffer.AsSpan(other._offset, other._length));

        public override bool Equals(object? obj) => obj is ByteSliceKey other && Equals(other);
        public override int GetHashCode() => _hash;
    }
}
