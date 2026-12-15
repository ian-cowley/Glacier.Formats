namespace Glacier.Formats.Parquet.Encodings;

using System;
using System.Buffers;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;

/// <summary>
/// Pure C# encoder and decoder for Apache Parquet <c>DELTA_BINARY_PACKED</c> (Encoding ID 5)
/// supporting both 32-bit (<see cref="int"/>) and 64-bit (<see cref="long"/>) integer streams.
/// </summary>
public static class DeltaBinaryPackedCodec
{
    private const int DefaultBlockSize = 128;
    private const int DefaultMiniblocksPerBlock = 4; // 32 values per miniblock

    /// <summary>Decodes a <c>DELTA_BINARY_PACKED</c> <c>INT32</c> payload into <paramref name="destination"/>.</summary>
    /// <returns>The number of values decoded and bytes consumed.</returns>
    public static int DecodeInt32(ReadOnlySpan<byte> source, Span<int> destination, out int bytesConsumed)
    {
        int offset = 0;
        int blockSize = checked((int)ReadUleb128(source, ref offset));
        int miniblocksPerBlock = checked((int)ReadUleb128(source, ref offset));
        int totalValues = checked((int)ReadUleb128(source, ref offset));
        long firstValue = ZigZagDecode64(ReadUleb128(source, ref offset));

        if (totalValues == 0)
        {
            bytesConsumed = offset;
            return 0;
        }

        if (totalValues > destination.Length)
        {
            throw new ArgumentException($"Destination span ({destination.Length}) is smaller than DELTA_BINARY_PACKED value count ({totalValues}).", nameof(destination));
        }

        ValidateBlockGeometry(blockSize, miniblocksPerBlock);
        int valuesPerMiniblock = blockSize / miniblocksPerBlock;

        destination[0] = unchecked((int)firstValue);
        int decoded = 1;
        long prev = firstValue;

        byte[]? bwArr = miniblocksPerBlock <= 64 ? null : ArrayPool<byte>.Shared.Rent(miniblocksPerBlock);
        Span<byte> bitWidths = bwArr != null ? bwArr.AsSpan(0, miniblocksPerBlock) : stackalloc byte[miniblocksPerBlock];
        uint[]? unpackArr = valuesPerMiniblock <= 128 ? null : ArrayPool<uint>.Shared.Rent(valuesPerMiniblock);
        Span<uint> deltas = unpackArr != null ? unpackArr.AsSpan(0, valuesPerMiniblock) : stackalloc uint[valuesPerMiniblock];

        try
        {
            while (decoded < totalValues)
            {
                long minDelta = ZigZagDecode64(ReadUleb128(source, ref offset));
                if (offset + miniblocksPerBlock > source.Length)
                {
                    throw new InvalidDataException("Truncated DELTA_BINARY_PACKED miniblock bitwidth list.");
                }
                source.Slice(offset, miniblocksPerBlock).CopyTo(bitWidths);
                offset += miniblocksPerBlock;

                for (int mb = 0; mb < miniblocksPerBlock; mb++)
                {
                    if (decoded >= totalValues)
                    {
                        break;
                    }

                    int bw = bitWidths[mb];
                    if ((uint)bw > 32u)
                    {
                        throw new InvalidDataException($"Invalid INT32 DELTA_BINARY_PACKED miniblock bitwidth {bw}.");
                    }

                    int remaining = totalValues - decoded;
                    int take = Math.Min(valuesPerMiniblock, remaining);
                    int fullBytes = (valuesPerMiniblock * bw + 7) >> 3;
                    int minBytes = (take * bw + 7) >> 3;

                    if (bw == 0)
                    {
                        for (int k = 0; k < take; k++)
                        {
                            prev = unchecked(prev + minDelta);
                            destination[decoded++] = unchecked((int)prev);
                        }
                        continue;
                    }

                    int availableBytes = source.Length - offset;
                    if (availableBytes < minBytes)
                    {
                        throw new InvalidDataException("Truncated DELTA_BINARY_PACKED INT32 miniblock body.");
                    }

                    int consumeBytes = availableBytes >= fullBytes ? fullBytes : minBytes;
                    int unpackCount = availableBytes >= fullBytes ? valuesPerMiniblock : take;
                    VectorizedBitUnpacker.Unpack(source.Slice(offset, consumeBytes), bw, deltas[..unpackCount]);
                    offset += consumeBytes;

                    for (int k = 0; k < take; k++)
                    {
                        prev = unchecked(prev + minDelta + deltas[k]);
                        destination[decoded++] = unchecked((int)prev);
                    }
                }
            }
        }
        finally
        {
            if (bwArr != null) ArrayPool<byte>.Shared.Return(bwArr);
            if (unpackArr != null) ArrayPool<uint>.Shared.Return(unpackArr);
        }

        bytesConsumed = offset;
        return totalValues;
    }

    /// <summary>Decodes a <c>DELTA_BINARY_PACKED</c> <c>INT64</c> payload into <paramref name="destination"/>.</summary>
    public static int DecodeInt64(ReadOnlySpan<byte> source, Span<long> destination, out int bytesConsumed)
    {
        int offset = 0;
        int blockSize = checked((int)ReadUleb128(source, ref offset));
        int miniblocksPerBlock = checked((int)ReadUleb128(source, ref offset));
        int totalValues = checked((int)ReadUleb128(source, ref offset));
        long firstValue = ZigZagDecode64(ReadUleb128(source, ref offset));

        if (totalValues == 0)
        {
            bytesConsumed = offset;
            return 0;
        }

        if (totalValues > destination.Length)
        {
            throw new ArgumentException($"Destination span ({destination.Length}) is smaller than DELTA_BINARY_PACKED value count ({totalValues}).", nameof(destination));
        }

        ValidateBlockGeometry(blockSize, miniblocksPerBlock);
        int valuesPerMiniblock = blockSize / miniblocksPerBlock;

        destination[0] = firstValue;
        int decoded = 1;
        long prev = firstValue;

        byte[]? bwArr = miniblocksPerBlock <= 64 ? null : ArrayPool<byte>.Shared.Rent(miniblocksPerBlock);
        Span<byte> bitWidths = bwArr != null ? bwArr.AsSpan(0, miniblocksPerBlock) : stackalloc byte[miniblocksPerBlock];
        ulong[]? unpackArr = valuesPerMiniblock <= 128 ? null : ArrayPool<ulong>.Shared.Rent(valuesPerMiniblock);
        Span<ulong> deltas = unpackArr != null ? unpackArr.AsSpan(0, valuesPerMiniblock) : stackalloc ulong[valuesPerMiniblock];

        try
        {
            while (decoded < totalValues)
            {
                long minDelta = ZigZagDecode64(ReadUleb128(source, ref offset));
                if (offset + miniblocksPerBlock > source.Length)
                {
                    throw new InvalidDataException("Truncated DELTA_BINARY_PACKED miniblock bitwidth list.");
                }
                source.Slice(offset, miniblocksPerBlock).CopyTo(bitWidths);
                offset += miniblocksPerBlock;

                for (int mb = 0; mb < miniblocksPerBlock; mb++)
                {
                    if (decoded >= totalValues)
                    {
                        break;
                    }

                    int bw = bitWidths[mb];
                    if ((uint)bw > 64u)
                    {
                        throw new InvalidDataException($"Invalid INT64 DELTA_BINARY_PACKED miniblock bitwidth {bw}.");
                    }

                    int remaining = totalValues - decoded;
                    int take = Math.Min(valuesPerMiniblock, remaining);
                    int fullBytes = (valuesPerMiniblock * bw + 7) >> 3;
                    int minBytes = (take * bw + 7) >> 3;

                    if (bw == 0)
                    {
                        for (int k = 0; k < take; k++)
                        {
                            prev = unchecked(prev + minDelta);
                            destination[decoded++] = prev;
                        }
                        continue;
                    }

                    int availableBytes = source.Length - offset;
                    if (availableBytes < minBytes)
                    {
                        throw new InvalidDataException("Truncated DELTA_BINARY_PACKED INT64 miniblock body.");
                    }

                    int consumeBytes = availableBytes >= fullBytes ? fullBytes : minBytes;
                    int unpackCount = availableBytes >= fullBytes ? valuesPerMiniblock : take;
                    VectorizedBitUnpacker.Unpack64(source.Slice(offset, consumeBytes), bw, deltas[..unpackCount]);
                    offset += consumeBytes;

                    for (int k = 0; k < take; k++)
                    {
                        prev = unchecked(prev + minDelta + (long)deltas[k]);
                        destination[decoded++] = prev;
                    }
                }
            }
        }
        finally
        {
            if (bwArr != null) ArrayPool<byte>.Shared.Return(bwArr);
            if (unpackArr != null) ArrayPool<ulong>.Shared.Return(unpackArr);
        }

        bytesConsumed = offset;
        return totalValues;
    }

    /// <summary>Encodes <paramref name="values"/> using <c>DELTA_BINARY_PACKED</c> into <paramref name="writer"/>.</summary>
    public static void EncodeInt32(ReadOnlySpan<int> values, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        WriteUleb128(writer, DefaultBlockSize);
        WriteUleb128(writer, DefaultMiniblocksPerBlock);
        WriteUleb128(writer, (ulong)(uint)values.Length);

        if (values.IsEmpty)
        {
            WriteUleb128(writer, 0);
            return;
        }

        WriteUleb128(writer, ZigZagEncode64(values[0]));
        if (values.Length == 1) return;

        const int valuesPerMiniblock = DefaultBlockSize / DefaultMiniblocksPerBlock; // 32
        Span<long> blockDeltas = stackalloc long[DefaultBlockSize];
        Span<byte> bitWidths = stackalloc byte[DefaultMiniblocksPerBlock];

        int idx = 1;
        long prev = values[0];

        while (idx < values.Length)
        {
            int blockCount = Math.Min(DefaultBlockSize, values.Length - idx);
            long minDelta = long.MaxValue;
            for (int i = 0; i < blockCount; i++)
            {
                long cur = values[idx + i];
                long d = cur - prev;
                blockDeltas[i] = d;
                if (d < minDelta) minDelta = d;
                prev = cur;
            }

            if (blockCount < DefaultBlockSize)
            {
                blockDeltas[blockCount..].Fill(minDelta);
            }

            WriteUleb128(writer, ZigZagEncode64(minDelta));

            int activeMiniblocks = (blockCount + valuesPerMiniblock - 1) / valuesPerMiniblock;
            for (int mb = 0; mb < DefaultMiniblocksPerBlock; mb++)
            {
                if (mb >= activeMiniblocks)
                {
                    bitWidths[mb] = 0;
                    continue;
                }

                ulong maxRel = 0;
                int baseIdx = mb * valuesPerMiniblock;
                int mbCount = Math.Min(valuesPerMiniblock, blockCount - baseIdx);
                for (int k = 0; k < mbCount; k++)
                {
                    ulong rel = (ulong)(blockDeltas[baseIdx + k] - minDelta);
                    maxRel |= rel;
                }
                bitWidths[mb] = maxRel == 0 ? (byte)0 : (byte)(64 - BitOperations.LeadingZeroCount(maxRel));
            }

            Span<byte> bwDst = writer.GetSpan(DefaultMiniblocksPerBlock);
            bitWidths.CopyTo(bwDst);
            writer.Advance(DefaultMiniblocksPerBlock);

            for (int mb = 0; mb < activeMiniblocks; mb++)
            {
                int bw = bitWidths[mb];
                if (bw == 0) continue;

                int byteLen = (valuesPerMiniblock * bw + 7) >> 3;
                Span<byte> packed = writer.GetSpan(byteLen);
                PackMiniblock(blockDeltas.Slice(mb * valuesPerMiniblock, valuesPerMiniblock), minDelta, bw, packed[..byteLen]);
                writer.Advance(byteLen);
            }

            idx += blockCount;
        }
    }

    /// <summary>Encodes 64-bit <paramref name="values"/> using <c>DELTA_BINARY_PACKED</c> into <paramref name="writer"/>.</summary>
    public static void EncodeInt64(ReadOnlySpan<long> values, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        WriteUleb128(writer, DefaultBlockSize);
        WriteUleb128(writer, DefaultMiniblocksPerBlock);
        WriteUleb128(writer, (ulong)(uint)values.Length);

        if (values.IsEmpty)
        {
            WriteUleb128(writer, 0);
            return;
        }

        WriteUleb128(writer, ZigZagEncode64(values[0]));
        if (values.Length == 1) return;

        const int valuesPerMiniblock = DefaultBlockSize / DefaultMiniblocksPerBlock; // 32
        Span<long> blockDeltas = stackalloc long[DefaultBlockSize];
        Span<byte> bitWidths = stackalloc byte[DefaultMiniblocksPerBlock];

        int idx = 1;
        long prev = values[0];

        while (idx < values.Length)
        {
            int blockCount = Math.Min(DefaultBlockSize, values.Length - idx);
            long minDelta = long.MaxValue;
            for (int i = 0; i < blockCount; i++)
            {
                long cur = values[idx + i];
                long d = unchecked(cur - prev);
                blockDeltas[i] = d;
                if (d < minDelta) minDelta = d;
                prev = cur;
            }

            if (blockCount < DefaultBlockSize)
            {
                blockDeltas[blockCount..].Fill(minDelta);
            }

            WriteUleb128(writer, ZigZagEncode64(minDelta));

            int activeMiniblocks = (blockCount + valuesPerMiniblock - 1) / valuesPerMiniblock;
            for (int mb = 0; mb < DefaultMiniblocksPerBlock; mb++)
            {
                if (mb >= activeMiniblocks)
                {
                    bitWidths[mb] = 0;
                    continue;
                }

                ulong maxRel = 0;
                int baseIdx = mb * valuesPerMiniblock;
                int mbCount = Math.Min(valuesPerMiniblock, blockCount - baseIdx);
                for (int k = 0; k < mbCount; k++)
                {
                    ulong rel = unchecked((ulong)(blockDeltas[baseIdx + k] - minDelta));
                    maxRel |= rel;
                }
                bitWidths[mb] = maxRel == 0 ? (byte)0 : (byte)(64 - BitOperations.LeadingZeroCount(maxRel));
            }

            Span<byte> bwDst = writer.GetSpan(DefaultMiniblocksPerBlock);
            bitWidths.CopyTo(bwDst);
            writer.Advance(DefaultMiniblocksPerBlock);

            for (int mb = 0; mb < activeMiniblocks; mb++)
            {
                int bw = bitWidths[mb];
                if (bw == 0) continue;

                int byteLen = (valuesPerMiniblock * bw + 7) >> 3;
                Span<byte> packed = writer.GetSpan(byteLen);
                PackMiniblock(blockDeltas.Slice(mb * valuesPerMiniblock, valuesPerMiniblock), minDelta, bw, packed[..byteLen]);
                writer.Advance(byteLen);
            }

            idx += blockCount;
        }
    }

    private static void PackMiniblock(ReadOnlySpan<long> deltas, long minDelta, int bitWidth, Span<byte> destination)
    {
        destination.Clear();
        if (bitWidth == 64)
        {
            for (int i = 0; i < deltas.Length; i++)
            {
                ulong rel = unchecked((ulong)(deltas[i] - minDelta));
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(i * 8, 8), rel);
            }
            return;
        }

        ulong mask = (1UL << bitWidth) - 1UL;
        int bitPos = 0;
        for (int i = 0; i < deltas.Length; i++)
        {
            ulong rel = unchecked((ulong)(deltas[i] - minDelta)) & mask;
            int remaining = bitWidth;
            while (remaining > 0)
            {
                int byteIdx = bitPos >> 3;
                int bitInByte = bitPos & 7;
                int take = Math.Min(remaining, 8 - bitInByte);
                byte chunk = (byte)((rel & ((1UL << take) - 1UL)) << bitInByte);
                destination[byteIdx] |= chunk;
                rel >>= take;
                bitPos += take;
                remaining -= take;
            }
        }
    }

    private static void ValidateBlockGeometry(int blockSize, int miniblocksPerBlock)
    {
        if (blockSize <= 0 || (blockSize & 127) != 0)
        {
            throw new InvalidDataException($"Invalid DELTA_BINARY_PACKED blockSize {blockSize}; must be a positive multiple of 128.");
        }
        if (miniblocksPerBlock <= 0 || blockSize % miniblocksPerBlock != 0 || ((blockSize / miniblocksPerBlock) & 31) != 0)
        {
            throw new InvalidDataException($"Invalid DELTA_BINARY_PACKED miniblock count {miniblocksPerBlock} for blockSize {blockSize}.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUleb128(ReadOnlySpan<byte> source, ref int offset)
    {
        ulong result = 0;
        int shift = 0;
        for (int i = 0; i < 10; i++)
        {
            if (offset >= source.Length)
            {
                throw new InvalidDataException("Truncated DELTA_BINARY_PACKED varint.");
            }
            byte b = source[offset++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
        }
        throw new InvalidDataException("Malformed DELTA_BINARY_PACKED varint exceeds 10 bytes.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteUleb128(IBufferWriter<byte> writer, ulong val)
    {
        Span<byte> dst = writer.GetSpan(10);
        int pos = 0;
        while ((val & ~0x7FUL) != 0)
        {
            dst[pos++] = (byte)((val & 0x7F) | 0x80);
            val >>= 7;
        }
        dst[pos++] = (byte)val;
        writer.Advance(pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ZigZagDecode64(ulong n) => (long)(n >> 1) ^ -((long)(n & 1UL));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ZigZagEncode64(long n) => (ulong)((n << 1) ^ (n >> 63));
}
