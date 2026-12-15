namespace Glacier.Formats.Arrow;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using K4os.Compression.LZ4;
using ZstdSharp;

/// <summary>
/// Buffer-level compression codecs supported by Glacier Compact Columnar IPC v2 and Apache Arrow IPC.
/// </summary>
public enum ArrowIpcCompressionCodec : byte
{
    /// <summary>No buffer compression.</summary>
    None = 0,
    /// <summary>Standard LZ4 Frame (<c>LZ4_FRAME</c>) compression.</summary>
    Lz4Frame = 1,
    /// <summary>Zstandard (<c>ZSTD</c>) compression.</summary>
    Zstd = 2
}

/// <summary>
/// Configuration options for <see cref="ArrowStreamWriter"/>, <see cref="ApacheArrowIpcWriter"/>, and <see cref="ApacheArrowIpcReader"/>.
/// </summary>
public sealed class ArrowIpcOptions
{
    /// <summary>Gets or sets the per-buffer compression codec (default <see cref="ArrowIpcCompressionCodec.None"/>).</summary>
    public ArrowIpcCompressionCodec Compression { get; set; } = ArrowIpcCompressionCodec.None;
    /// <summary>
    /// Gets or sets the minimum fractional size savings required to emit a compressed buffer (<c>0.0..1.0</c>, default <c>0.0</c>).
    /// When compressed size exceeds <c>(1 - MinSpaceSavings) * raw.Length</c>, the buffer is stored uncompressed with <c>-1L</c> length prefix.
    /// </summary>
    public double MinSpaceSavings { get; set; }
    /// <summary>Gets or sets the Zstandard compression level (default <c>3</c>).</summary>
    public int ZstdCompressionLevel { get; set; } = 3;
}

internal static class ArrowBufferCompression
{
    private const uint Lz4FrameMagic = 0x184D2204u;
    private const uint Lz4SkippableMagicMask = 0xFFFFFFF0u;
    private const uint Lz4SkippableMagicValue = 0x184D2A50u;

    public static int CompressWithArrowPrefix(
        ReadOnlySpan<byte> raw,
        ArrowIpcOptions options,
        out byte[]? rented,
        out bool storedUncompressed)
    {
        if (raw.IsEmpty || options.Compression == ArrowIpcCompressionCodec.None)
        {
            rented = null;
            storedUncompressed = true;
            return 0;
        }

        int maxPayload = options.Compression switch
        {
            ArrowIpcCompressionCodec.Lz4Frame => 19 + LZ4Codec.MaximumOutputSize(raw.Length),
            ArrowIpcCompressionCodec.Zstd => Compressor.GetCompressBound(raw.Length),
            _ => throw new NotSupportedException($"Unsupported Arrow IPC compression codec '{options.Compression}'.")
        };

        byte[] buf = ArrayPool<byte>.Shared.Rent(checked(8 + maxPayload));
        int compPayloadLen;
        if (options.Compression == ArrowIpcCompressionCodec.Lz4Frame)
        {
            compPayloadLen = EncodeLz4Frame(raw, buf.AsSpan(8));
        }
        else
        {
            using var compressor = new Compressor(options.ZstdCompressionLevel);
            compPayloadLen = compressor.Wrap(raw, buf.AsSpan(8));
        }

        double maxAllowed = raw.Length * (1.0 - Math.Clamp(options.MinSpaceSavings, 0.0, 0.99));
        if (compPayloadLen >= raw.Length || compPayloadLen > maxAllowed)
        {
            ArrayPool<byte>.Shared.Return(buf);
            rented = ArrayPool<byte>.Shared.Rent(checked(8 + raw.Length));
            BinaryPrimitives.WriteInt64LittleEndian(rented.AsSpan(0, 8), -1L);
            raw.CopyTo(rented.AsSpan(8));
            storedUncompressed = true;
            return 8 + raw.Length;
        }

        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), raw.Length);
        rented = buf;
        storedUncompressed = false;
        return 8 + compPayloadLen;
    }

    public static ReadOnlyMemory<byte> DecompressArrowPrefixedBuffer(
        ReadOnlySpan<byte> framed,
        ArrowIpcCompressionCodec codec)
    {
        if (framed.IsEmpty) return ReadOnlyMemory<byte>.Empty;
        if (framed.Length < 8)
        {
            throw new InvalidDataException("Truncated compressed Arrow IPC buffer (missing 8-byte length prefix).");
        }

        long uncompLen64 = BinaryPrimitives.ReadInt64LittleEndian(framed[..8]);
        ReadOnlySpan<byte> payload = framed[8..];

        if (uncompLen64 == -1L)
        {
            return payload.ToArray();
        }
        if (uncompLen64 < 0 || uncompLen64 > Array.MaxLength)
        {
            throw new InvalidDataException($"Invalid Arrow IPC uncompressed buffer length: {uncompLen64}.");
        }
        if (uncompLen64 == 0)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        int uncompLen = (int)uncompLen64;
        byte[] output = GC.AllocateUninitializedArray<byte>(uncompLen);

        if (codec == ArrowIpcCompressionCodec.Lz4Frame)
        {
            DecodeLz4Frame(payload, output);
            return output;
        }

        if (codec == ArrowIpcCompressionCodec.Zstd)
        {
            using var decompressor = new Decompressor();
            int decoded = decompressor.Unwrap(payload, output);
            if (decoded != uncompLen)
            {
                throw new InvalidDataException($"Arrow IPC ZSTD buffer length mismatch: expected {uncompLen}, decoded {decoded}.");
            }
            return output;
        }

        throw new NotSupportedException($"Unsupported Arrow IPC compression codec '{codec}'.");
    }

    internal static int EncodeLz4Frame(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        // Standard LZ4 Frame:
        // [4B Magic 0x184D2204][FLG=0x60 (v01, B.Indep=1)][BD=0x70 (4MB)][HC 1B]
        // [4B blockSize (0x80000000|len if uncomp, else len)][block][4B EndMark 0]
        const int maxBlockSize = 4 * 1024 * 1024;
        int pos = 0;

        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(pos, 4), Lz4FrameMagic);
        pos += 4;
        destination[pos] = 0x60; // Version 01, B.Indep = 1, B.Checksum = 0, C.Size = 0, C.Checksum = 0
        destination[pos + 1] = 0x70; // 4 MB max block size
        uint headerHash = XxHash32(destination.Slice(pos, 2), 0);
        destination[pos + 2] = (byte)((headerHash >> 8) & 0xFF);
        pos += 3;

        int srcOff = 0;
        while (srcOff < source.Length)
        {
            int chunkLen = Math.Min(maxBlockSize, source.Length - srcOff);
            ReadOnlySpan<byte> chunk = source.Slice(srcOff, chunkLen);
            int maxOut = LZ4Codec.MaximumOutputSize(chunkLen);
            int encoded = LZ4Codec.Encode(chunk, destination.Slice(pos + 4, maxOut));

            if (encoded > 0 && encoded < chunkLen)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(pos, 4), (uint)encoded);
                pos += 4 + encoded;
            }
            else
            {
                // Store block uncompressed with high bit set
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(pos, 4), 0x80000000u | (uint)chunkLen);
                chunk.CopyTo(destination.Slice(pos + 4));
                pos += 4 + chunkLen;
            }

            srcOff += chunkLen;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(pos, 4), 0u); // EndMark
        return pos + 4;
    }

    internal static void DecodeLz4Frame(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int srcPos = 0;
        int dstPos = 0;

        while (srcPos < source.Length)
        {
            if (srcPos + 4 > source.Length)
            {
                throw new InvalidDataException("Truncated LZ4 frame magic.");
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(srcPos, 4));
            srcPos += 4;

            if ((magic & Lz4SkippableMagicMask) == Lz4SkippableMagicValue)
            {
                if (srcPos + 4 > source.Length) throw new InvalidDataException("Truncated LZ4 skippable frame.");
                uint skipLen = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(srcPos, 4));
                srcPos = checked((int)(srcPos + 4L + skipLen));
                continue;
            }

            if (magic != Lz4FrameMagic)
            {
                throw new InvalidDataException($"Invalid LZ4 frame magic 0x{magic:X8}.");
            }

            if (srcPos + 3 > source.Length) throw new InvalidDataException("Truncated LZ4 frame descriptor.");
            int descStart = srcPos;
            byte flg = source[srcPos++];
            byte bd = source[srcPos++];

            int version = (flg >> 6) & 0x03;
            if (version != 1) throw new InvalidDataException($"Unsupported LZ4 frame version {version}.");

            bool blockChecksum = (flg & 0x10) != 0;
            bool hasContentSize = (flg & 0x08) != 0;
            bool contentChecksum = (flg & 0x04) != 0;
            bool hasDictId = (flg & 0x01) != 0;

            if (hasContentSize) srcPos += 8;
            if (hasDictId) srcPos += 4;
            if (srcPos >= source.Length) throw new InvalidDataException("Truncated LZ4 frame header checksum.");

            byte expectedHc = (byte)((XxHash32(source.Slice(descStart, srcPos - descStart), 0) >> 8) & 0xFF);
            byte actualHc = source[srcPos++];
            if (actualHc != expectedHc)
            {
                throw new InvalidDataException("LZ4 frame header checksum mismatch.");
            }

            int blockMaxSize = ((bd >> 4) & 0x07) switch
            {
                4 => 64 * 1024,
                5 => 256 * 1024,
                6 => 1024 * 1024,
                7 => 4 * 1024 * 1024,
                _ => throw new InvalidDataException("Invalid LZ4 frame block max size.")
            };

            while (true)
            {
                if (srcPos + 4 > source.Length) throw new InvalidDataException("Truncated LZ4 frame block size.");
                uint blockHdr = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(srcPos, 4));
                srcPos += 4;

                if (blockHdr == 0)
                {
                    break; // EndMark
                }

                bool isUncompressed = (blockHdr & 0x80000000u) != 0;
                int blockSize = (int)(blockHdr & 0x7FFFFFFFu);
                if (blockSize < 0 || (long)srcPos + blockSize > source.Length)
                {
                    throw new InvalidDataException($"Invalid LZ4 frame block size {blockSize}.");
                }

                ReadOnlySpan<byte> blockData = source.Slice(srcPos, blockSize);
                srcPos += blockSize;
                if (blockChecksum) srcPos += 4;

                if (isUncompressed)
                {
                    if (dstPos + blockSize > destination.Length) throw new InvalidDataException("LZ4 frame output exceeds expected buffer size.");
                    blockData.CopyTo(destination.Slice(dstPos, blockSize));
                    dstPos += blockSize;
                }
                else
                {
                    int remaining = destination.Length - dstPos;
                    int decoded = LZ4Codec.Decode(blockData, destination.Slice(dstPos, Math.Min(remaining, blockMaxSize)));
                    if (decoded < 0)
                    {
                        throw new InvalidDataException("LZ4 frame block decompression failed.");
                    }
                    dstPos += decoded;
                }
            }

            if (contentChecksum)
            {
                if (srcPos + 4 > source.Length) throw new InvalidDataException("Truncated LZ4 frame content checksum.");
                uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(srcPos, 4));
                srcPos += 4;
                uint actualCrc = XxHash32(destination[..dstPos], 0);
                if (actualCrc != expectedCrc)
                {
                    throw new InvalidDataException("LZ4 frame content checksum mismatch.");
                }
            }
        }

        if (dstPos != destination.Length)
        {
            throw new InvalidDataException($"LZ4 frame decoded {dstPos} bytes, expected {destination.Length} bytes.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static uint XxHash32(ReadOnlySpan<byte> data, uint seed = 0)
    {
        const uint p1 = 2654435761u;
        const uint p2 = 2246822519u;
        const uint p3 = 3266489917u;
        const uint p4 = 668265263u;
        const uint p5 = 374761393u;

        int len = data.Length;
        int offset = 0;
        uint h;

        if (len >= 16)
        {
            uint v1 = unchecked(seed + p1 + p2);
            uint v2 = unchecked(seed + p2);
            uint v3 = seed;
            uint v4 = unchecked(seed - p1);

            int limit = len - 16;
            do
            {
                v1 = unchecked(BitOperations.RotateLeft(v1 + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) * p2, 13) * p1);
                v2 = unchecked(BitOperations.RotateLeft(v2 + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4)) * p2, 13) * p1);
                v3 = unchecked(BitOperations.RotateLeft(v3 + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 8, 4)) * p2, 13) * p1);
                v4 = unchecked(BitOperations.RotateLeft(v4 + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 12, 4)) * p2, 13) * p1);
                offset += 16;
            } while (offset <= limit);

            h = unchecked(BitOperations.RotateLeft(v1, 1)
                + BitOperations.RotateLeft(v2, 7)
                + BitOperations.RotateLeft(v3, 12)
                + BitOperations.RotateLeft(v4, 18));
        }
        else
        {
            h = unchecked(seed + p5);
        }

        h = unchecked(h + (uint)len);

        while (offset <= len - 4)
        {
            h = unchecked(h + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) * p3);
            h = unchecked(BitOperations.RotateLeft(h, 17) * p4);
            offset += 4;
        }

        while (offset < len)
        {
            h = unchecked(h + data[offset++] * p5);
            h = unchecked(BitOperations.RotateLeft(h, 11) * p1);
        }

        h ^= h >> 15;
        h = unchecked(h * p2);
        h ^= h >> 13;
        h = unchecked(h * p3);
        h ^= h >> 16;
        return h;
    }
}
