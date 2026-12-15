namespace Glacier.Formats.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using K4os.Compression.LZ4;
using ZstdSharp;

/// <summary>
/// Unified zero-reflection compression and decompression dispatcher for Apache Parquet v1/v2 page payloads.
/// Supports <see cref="CompressionCodec.Uncompressed"/>, <see cref="CompressionCodec.Snappy"/>,
/// <see cref="CompressionCodec.Gzip"/>, <see cref="CompressionCodec.Brotli"/>,
/// <see cref="CompressionCodec.Lz4"/>, <see cref="CompressionCodec.Zstd"/>, and <see cref="CompressionCodec.Lz4Raw"/>.
/// </summary>
internal static class ParquetCompression
{
    internal static int Compress(
        CompressionCodec codec,
        ReadOnlySpan<byte> source,
        out byte[]? rentedBuffer,
        int zstdLevel = 3)
    {
        switch (codec)
        {
            case CompressionCodec.Uncompressed:
                rentedBuffer = null;
                return source.Length;

            case CompressionCodec.Snappy:
            {
                int maxLen = SnappyCodec.GetMaxCompressedLength(source.Length);
                rentedBuffer = ArrayPool<byte>.Shared.Rent(maxLen);
                return SnappyCodec.Compress(source, rentedBuffer);
            }

            case CompressionCodec.Lz4Raw:
            {
                int maxLen = LZ4Codec.MaximumOutputSize(source.Length);
                rentedBuffer = ArrayPool<byte>.Shared.Rent(maxLen);
                int written = LZ4Codec.Encode(source, rentedBuffer);
                if (written < 0)
                {
                    ArrayPool<byte>.Shared.Return(rentedBuffer);
                    rentedBuffer = null;
                    throw new InvalidDataException("LZ4_RAW compression failed.");
                }
                return written;
            }

            case CompressionCodec.Lz4:
            {
                // Hadoop LZ4 block framing: [4B BE uncompressedLen][4B BE compressedLen][raw LZ4 block]
                int maxBlock = LZ4Codec.MaximumOutputSize(source.Length);
                rentedBuffer = ArrayPool<byte>.Shared.Rent(checked(8 + maxBlock));
                int written = LZ4Codec.Encode(source, rentedBuffer.AsSpan(8));
                if (written < 0)
                {
                    ArrayPool<byte>.Shared.Return(rentedBuffer);
                    rentedBuffer = null;
                    throw new InvalidDataException("LZ4 compression failed.");
                }
                BinaryPrimitives.WriteInt32BigEndian(rentedBuffer.AsSpan(0, 4), source.Length);
                BinaryPrimitives.WriteInt32BigEndian(rentedBuffer.AsSpan(4, 4), written);
                return 8 + written;
            }

            case CompressionCodec.Zstd:
            {
                int maxLen = Compressor.GetCompressBound(source.Length);
                rentedBuffer = ArrayPool<byte>.Shared.Rent(maxLen);
                using var compressor = new Compressor(zstdLevel);
                int written = compressor.Wrap(source, rentedBuffer);
                return written;
            }

            case CompressionCodec.Gzip:
            {
                using var ms = new MemoryStream(Math.Max(source.Length / 2, 64));
                using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    gzip.Write(source);
                }
                int len = checked((int)ms.Length);
                rentedBuffer = ArrayPool<byte>.Shared.Rent(len);
                if (ms.TryGetBuffer(out var seg))
                {
                    seg.AsSpan(0, len).CopyTo(rentedBuffer);
                }
                else
                {
                    ms.ToArray().AsSpan().CopyTo(rentedBuffer);
                }
                return len;
            }

            case CompressionCodec.Brotli:
            {
                int maxLen = BrotliEncoder.GetMaxCompressedLength(source.Length);
                rentedBuffer = ArrayPool<byte>.Shared.Rent(maxLen);
                if (!BrotliEncoder.TryCompress(source, rentedBuffer, out int written, quality: 5, window: 22))
                {
                    ArrayPool<byte>.Shared.Return(rentedBuffer);
                    rentedBuffer = null;
                    throw new InvalidDataException("Brotli compression failed.");
                }
                return written;
            }

            default:
                throw new NotSupportedException($"Unsupported Parquet compression codec '{codec}'.");
        }
    }

    internal static int Decompress(
        CompressionCodec codec,
        ReadOnlySpan<byte> compressed,
        Span<byte> destination)
    {
        switch (codec)
        {
            case CompressionCodec.Uncompressed:
                if (compressed.Length != destination.Length)
                {
                    throw new InvalidDataException($"Uncompressed Parquet page size mismatch: expected {destination.Length}, got {compressed.Length}.");
                }
                compressed.CopyTo(destination);
                return compressed.Length;

            case CompressionCodec.Snappy:
            {
                int decoded = SnappyCodec.Decompress(compressed, destination);
                if (decoded != destination.Length)
                {
                    throw new InvalidDataException($"Parquet Snappy page size mismatch: expected {destination.Length} bytes, decoded {decoded} bytes.");
                }
                return decoded;
            }

            case CompressionCodec.Lz4Raw:
            {
                if (destination.IsEmpty && compressed.IsEmpty) return 0;
                int decoded = LZ4Codec.Decode(compressed, destination);
                if (decoded != destination.Length)
                {
                    throw new InvalidDataException($"Parquet LZ4_RAW page size mismatch: expected {destination.Length} bytes, decoded {decoded} bytes.");
                }
                return decoded;
            }

            case CompressionCodec.Lz4:
                return DecompressLegacyLz4(compressed, destination);

            case CompressionCodec.Zstd:
            {
                if (destination.IsEmpty && compressed.IsEmpty) return 0;
                using var decompressor = new Decompressor();
                int decoded = decompressor.Unwrap(compressed, destination);
                if (decoded != destination.Length)
                {
                    throw new InvalidDataException($"Parquet ZSTD page size mismatch: expected {destination.Length} bytes, decoded {decoded} bytes.");
                }
                return decoded;
            }

            case CompressionCodec.Gzip:
            {
                if (destination.IsEmpty && compressed.IsEmpty) return 0;
                byte[] rentedSrc = ArrayPool<byte>.Shared.Rent(compressed.Length);
                try
                {
                    compressed.CopyTo(rentedSrc);
                    using var ms = new MemoryStream(rentedSrc, 0, compressed.Length, writable: false);
                    using var gzip = new GZipStream(ms, CompressionMode.Decompress, leaveOpen: false);
                    int total = 0;
                    while (total < destination.Length)
                    {
                        int n = gzip.Read(destination[total..]);
                        if (n == 0) break;
                        total += n;
                    }
                    if (total != destination.Length)
                    {
                        throw new InvalidDataException($"Parquet GZIP page size mismatch: expected {destination.Length} bytes, decoded {total} bytes.");
                    }
                    return total;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rentedSrc);
                }
            }

            case CompressionCodec.Brotli:
            {
                if (destination.IsEmpty && compressed.IsEmpty) return 0;
                if (!BrotliDecoder.TryDecompress(compressed, destination, out int written) || written != destination.Length)
                {
                    throw new InvalidDataException($"Parquet Brotli page size mismatch: expected {destination.Length} bytes, decoded {written} bytes.");
                }
                return written;
            }

            default:
                throw new NotSupportedException($"Unsupported Parquet compression codec '{codec}'.");
        }
    }

    private static int DecompressLegacyLz4(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        if (destination.IsEmpty && compressed.IsEmpty) return 0;

        // Check Hadoop BlockCompressorStream header: [4B BE totalUncomp][4B BE blockComp]...
        if (compressed.Length >= 8)
        {
            int hdrUncomp = BinaryPrimitives.ReadInt32BigEndian(compressed[..4]);
            if (hdrUncomp == destination.Length)
            {
                int pos = 4;
                int outPos = 0;
                while (pos < compressed.Length && outPos < destination.Length)
                {
                    if (pos + 4 > compressed.Length) break;
                    int blockComp = BinaryPrimitives.ReadInt32BigEndian(compressed.Slice(pos, 4));
                    pos += 4;
                    if (blockComp < 0 || pos + blockComp > compressed.Length)
                    {
                        // Fall back to raw LZ4
                        outPos = -1;
                        break;
                    }
                    int decoded = LZ4Codec.Decode(compressed.Slice(pos, blockComp), destination[outPos..]);
                    if (decoded < 0)
                    {
                        outPos = -1;
                        break;
                    }
                    pos += blockComp;
                    outPos += decoded;
                }

                if (outPos == destination.Length && pos == compressed.Length)
                {
                    return outPos;
                }
            }
        }

        // Raw LZ4 fallback (used by several modern writers even under CompressionCodec.Lz4)
        int rawDecoded = LZ4Codec.Decode(compressed, destination);
        if (rawDecoded != destination.Length)
        {
            throw new InvalidDataException($"Parquet LZ4 page size mismatch: expected {destination.Length} bytes, decoded {rawDecoded} bytes.");
        }
        return rawDecoded;
    }
}
