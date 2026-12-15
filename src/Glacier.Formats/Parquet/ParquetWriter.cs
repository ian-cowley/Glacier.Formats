namespace Glacier.Formats.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet.Encodings;

/// <summary>
/// High-performance Apache Parquet v1/v2 writer supporting <see cref="CompressionCodec.Uncompressed"/>,
/// <see cref="CompressionCodec.Snappy"/>, <see cref="CompressionCodec.Gzip"/>, <see cref="CompressionCodec.Brotli"/>,
/// <see cref="CompressionCodec.Lz4"/>, <see cref="CompressionCodec.Lz4Raw"/>, and <see cref="CompressionCodec.Zstd"/>;
/// <c>PLAIN</c>, <c>RLE_DICTIONARY</c>, <c>DELTA_BINARY_PACKED</c>, <c>DELTA_LENGTH_BYTE_ARRAY</c>,
/// <c>DELTA_BYTE_ARRAY</c>, and <c>BYTE_STREAM_SPLIT</c> encodings; <see cref="PageType.DataPageV2"/>;
/// nested <c>Struct</c>/<c>List</c>/<c>Map</c> Dremel shredding; <see cref="ParquetStatistics"/>,
/// <see cref="ColumnIndex"/>/<see cref="OffsetIndex"/>; and Split Block Bloom Filters.
/// </summary>
public static partial class ParquetWriter
{
    private static ReadOnlySpan<byte> Magic => "PAR1"u8;

    /// <summary>Writes a single <see cref="ArrowRecordBatch"/> as a Parquet file at <paramref name="filePath"/>.</summary>
    public static void WriteFile(string filePath, ArrowRecordBatch batch, CompressionCodec codec = CompressionCodec.Snappy)
    {
        ArgumentNullException.ThrowIfNull(batch);
        WriteFile(filePath, [batch], codec);
    }

    /// <summary>Writes multiple <see cref="ArrowRecordBatch"/> instances as Parquet row groups to <paramref name="filePath"/>.</summary>
    public static void WriteFile(string filePath, IReadOnlyList<ArrowRecordBatch> batches, CompressionCodec codec = CompressionCodec.Snappy)
    {
        ArgumentNullException.ThrowIfNull(batches);
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteStream(fs, batches, codec);
    }

    /// <summary>Writes a single <see cref="ArrowRecordBatch"/> as a Parquet file using <paramref name="options"/>.</summary>
    public static void WriteFile(string filePath, ArrowRecordBatch batch, ParquetWriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(options);
        WriteFile(filePath, [batch], options);
    }

    /// <summary>Writes multiple <see cref="ArrowRecordBatch"/> instances as a Parquet file using <paramref name="options"/>.</summary>
    public static void WriteFile(string filePath, IReadOnlyList<ArrowRecordBatch> batches, ParquetWriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(options);
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteStream(fs, batches, options);
    }

    /// <summary>Serializes a single <see cref="ArrowRecordBatch"/> into a Parquet byte array.</summary>
    public static byte[] WriteToBytes(ArrowRecordBatch batch, CompressionCodec codec = CompressionCodec.Snappy)
    {
        ArgumentNullException.ThrowIfNull(batch);
        using var ms = new MemoryStream();
        WriteStream(ms, [batch], codec);
        return ms.ToArray();
    }

    /// <summary>Serializes a single <see cref="ArrowRecordBatch"/> into a Parquet byte array using <paramref name="options"/>.</summary>
    public static byte[] WriteToBytes(ArrowRecordBatch batch, ParquetWriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(options);
        using var ms = new MemoryStream();
        WriteStream(ms, [batch], options);
        return ms.ToArray();
    }

    /// <summary>Serializes multiple <see cref="ArrowRecordBatch"/> instances into a Parquet byte array using <paramref name="options"/>.</summary>
    public static byte[] WriteToBytes(IReadOnlyList<ArrowRecordBatch> batches, ParquetWriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(options);
        using var ms = new MemoryStream();
        WriteStream(ms, batches, options);
        return ms.ToArray();
    }

    /// <summary>Writes a single <see cref="ArrowRecordBatch"/> as a Parquet stream.</summary>
    public static void WriteStream(Stream stream, ArrowRecordBatch batch, CompressionCodec codec = CompressionCodec.Snappy)
    {
        ArgumentNullException.ThrowIfNull(batch);
        WriteStream(stream, [batch], codec);
    }

    /// <summary>Writes a single <see cref="ArrowRecordBatch"/> as a Parquet stream using <paramref name="options"/>.</summary>
    public static void WriteStream(Stream stream, ArrowRecordBatch batch, ParquetWriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(options);
        WriteStream(stream, [batch], options);
    }

    /// <summary>Writes multiple <see cref="ArrowRecordBatch"/> instances as Parquet row groups to <paramref name="stream"/>.</summary>
    public static void WriteStream(Stream stream, IReadOnlyList<ArrowRecordBatch> batches, CompressionCodec codec = CompressionCodec.Snappy)
    {
        var legacyOptions = new ParquetWriteOptions
        {
            Codec = codec,
            PageVersion = ParquetPageVersion.V1,
            Encoding = ParquetColumnEncodingStrategy.Plain,
            WriteStatistics = false,
            WritePageIndex = false,
            WriteBloomFilters = false,
            CreatedBy = "Glacier.Formats 1.0"
        };
        WriteStream(stream, batches, legacyOptions);
    }

    /// <summary>Writes multiple <see cref="ArrowRecordBatch"/> instances as Parquet row groups to <paramref name="stream"/> using <paramref name="options"/>.</summary>
    public static void WriteStream(Stream stream, IReadOnlyList<ArrowRecordBatch> batches, ParquetWriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(options);

        ValidateCodec(options.Codec);

        stream.Write(Magic);
        using var bufferWriter = new PooledBufferWriter(4096);

        if (batches.Count == 0)
        {
            var emptyMeta = new FileMetaData
            {
                Version = options.PageVersion == ParquetPageVersion.V2 ? 2 : 1,
                Schema = [new SchemaElement { Name = "schema", NumChildren = 0 }],
                NumRows = 0,
                RowGroups = [],
                CreatedBy = options.CreatedBy
            };
            WriteFooter(stream, emptyMeta, bufferWriter);
            return;
        }

        // Split batches if RowGroupSize > 0
        IReadOnlyList<ArrowRecordBatch> effectiveBatches = SplitBatchesIfRequested(batches, options.RowGroupSize);
        ArrowRecordBatch firstBatch = effectiveBatches[0] ?? throw new ArgumentException("Batch at index 0 is null.", nameof(batches));

        var schemaTree = ParquetSchemaTree.FromArrowSchema(firstBatch.Schema);

        // If flat & v1 legacy plain-only fast path (no stats/index/bloom), keep the ultra-fast v1 zero-copy path
        if (schemaTree.IsFlat &&
            options.PageVersion == ParquetPageVersion.V1 &&
            options.Encoding == ParquetColumnEncodingStrategy.Plain &&
            options.ColumnEncodings == null &&
            options.MaxPageRows <= 0 &&
            !options.WriteStatistics &&
            !options.WritePageIndex &&
            !options.WriteBloomFilters)
        {
            WriteFlatLegacyV1Stream(stream, effectiveBatches, firstBatch, schemaTree, options, bufferWriter);
            return;
        }

        WriteAdvancedStream(stream, effectiveBatches, firstBatch, schemaTree, options, bufferWriter);
    }

    private static void ValidateCodec(CompressionCodec codec)
    {
        switch (codec)
        {
            case CompressionCodec.Uncompressed:
            case CompressionCodec.Snappy:
            case CompressionCodec.Gzip:
            case CompressionCodec.Brotli:
            case CompressionCodec.Lz4:
            case CompressionCodec.Zstd:
            case CompressionCodec.Lz4Raw:
                return;
            default:
                throw new NotSupportedException($"Unsupported Parquet compression codec '{codec}'.");
        }
    }

    private static IReadOnlyList<ArrowRecordBatch> SplitBatchesIfRequested(IReadOnlyList<ArrowRecordBatch> batches, int rowGroupSize)
    {
        if (rowGroupSize <= 0) return batches;
        var result = new List<ArrowRecordBatch>(batches.Count);
        for (int b = 0; b < batches.Count; b++)
        {
            var batch = batches[b] ?? throw new ArgumentException($"Batch at index {b} is null.", nameof(batches));
            if (batch.RowCount <= rowGroupSize)
            {
                result.Add(batch);
                continue;
            }
            for (int offset = 0; offset < batch.RowCount; offset += rowGroupSize)
            {
                int len = Math.Min(rowGroupSize, batch.RowCount - offset);
                result.Add(batch.Slice(offset, len));
            }
        }
        return result;
    }

    private static void WriteFlatLegacyV1Stream(
        Stream stream,
        IReadOnlyList<ArrowRecordBatch> batches,
        ArrowRecordBatch firstBatch,
        ParquetSchemaTree schemaTree,
        ParquetWriteOptions options,
        PooledBufferWriter bufferWriter)
    {
        using var headerWriter = new PooledBufferWriter(256);
        var rowGroups = new List<RowGroup>(batches.Count);
        long totalRows = 0;

        for (int rgIdx = 0; rgIdx < batches.Count; rgIdx++)
        {
            var batch = batches[rgIdx] ?? throw new ArgumentException($"Batch at index {rgIdx} is null.", nameof(batches));
            ValidateBatchCompatibility(batch, firstBatch, rgIdx);

            var columnChunks = new List<ColumnChunk>(batch.Columns.Count);
            long totalRowGroupBytes = 0;

            for (int i = 0; i < batch.Columns.Count; i++)
            {
                var col = batch.Columns[i];
                var leaf = schemaTree.Leaves[i];
                long chunkOffset = stream.Position;

                int uncompressedSize;
                ReadOnlySpan<byte> directUncompressedSpan = ReadOnlySpan<byte>.Empty;
                bool useDirectZeroCopy = false;

                if (!col.Field.IsNullable && options.Codec == CompressionCodec.Uncompressed && TryGetDirectPlainSpan(col, out directUncompressedSpan))
                {
                    useDirectZeroCopy = true;
                    uncompressedSize = directUncompressedSpan.Length;
                }
                else
                {
                    bufferWriter.Reset();
                    EncodeFlatV1ColumnPage(col, bufferWriter);
                    uncompressedSize = bufferWriter.WrittenCount;
                }

                byte[]? compBuf = null;
                try
                {
                    int compressedSize = useDirectZeroCopy
                        ? uncompressedSize
                        : ParquetCompression.Compress(options.Codec, bufferWriter.WrittenSpan, out compBuf, options.ZstdCompressionLevel);

                    var pageHeader = new PageHeader
                    {
                        Type = PageType.DataPage,
                        UncompressedPageSize = uncompressedSize,
                        CompressedPageSize = compressedSize,
                        DataPageHeader = new DataPageHeader
                        {
                            NumValues = col.Length,
                            Encoding = ParquetEncoding.Plain,
                            DefinitionLevelEncoding = ParquetEncoding.Rle,
                            RepetitionLevelEncoding = ParquetEncoding.Rle
                        }
                    };

                    headerWriter.Reset();
                    ParquetThriftCodec.WritePageHeader(headerWriter, pageHeader);
                    stream.Write(headerWriter.WrittenSpan);

                    if (compBuf != null) stream.Write(compBuf.AsSpan(0, compressedSize));
                    else if (useDirectZeroCopy) stream.Write(directUncompressedSpan);
                    else stream.Write(bufferWriter.WrittenSpan);

                    long chunkTotalBytes = headerWriter.WrittenCount + (long)compressedSize;
                    totalRowGroupBytes += chunkTotalBytes;

                    List<ParquetEncoding> encodings = col.Field.IsNullable
                        ? [ParquetEncoding.Rle, ParquetEncoding.Plain]
                        : [ParquetEncoding.Plain];

                    columnChunks.Add(new ColumnChunk
                    {
                        FileOffset = chunkOffset,
                        MetaData = new ColumnMetaData
                        {
                            Type = leaf.PhysicalType,
                            Encodings = encodings,
                            PathInSchema = leaf.PathInSchema,
                            Codec = options.Codec,
                            NumValues = col.Length,
                            TotalUncompressedSize = headerWriter.WrittenCount + (long)uncompressedSize,
                            TotalCompressedSize = chunkTotalBytes,
                            DataPageOffset = chunkOffset
                        }
                    });
                }
                finally
                {
                    if (compBuf != null) ArrayPool<byte>.Shared.Return(compBuf);
                }
            }

            rowGroups.Add(new RowGroup
            {
                Columns = columnChunks,
                NumRows = batch.RowCount,
                TotalByteSize = totalRowGroupBytes
            });
            totalRows += batch.RowCount;
        }

        var legacySchemaElements = new List<SchemaElement>(firstBatch.Columns.Count + 1)
        {
            new() { Name = "schema", NumChildren = firstBatch.Columns.Count }
        };
        for (int i = 0; i < firstBatch.Columns.Count; i++)
        {
            var col = firstBatch.Columns[i];
            legacySchemaElements.Add(new SchemaElement
            {
                Name = col.Field.Name,
                Type = schemaTree.Leaves[i].PhysicalType,
                RepetitionType = col.Field.IsNullable ? FieldRepetitionType.Optional : FieldRepetitionType.Required,
                ConvertedType = col.Field.DataType.Id == ArrowTypeId.Utf8 ? 0 : null
            });
        }

        var fileMetadata = new FileMetaData
        {
            Version = 1,
            Schema = legacySchemaElements,
            NumRows = totalRows,
            RowGroups = rowGroups,
            CreatedBy = options.CreatedBy
        };

        WriteFooter(stream, fileMetadata, bufferWriter);
    }

    private static void ValidateBatchCompatibility(ArrowRecordBatch batch, ArrowRecordBatch firstBatch, int rgIdx)
    {
        if (batch.RowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batch), $"Batch {rgIdx} has negative RowCount {batch.RowCount}.");
        }

        if (batch.Columns.Count != firstBatch.Columns.Count)
        {
            throw new ArgumentException($"Batch {rgIdx} column count ({batch.Columns.Count}) does not match schema ({firstBatch.Columns.Count}).");
        }

        for (int i = 0; i < batch.Columns.Count; i++)
        {
            var col = batch.Columns[i];
            var exp = firstBatch.Columns[i];
            if (col.Length != batch.RowCount)
            {
                throw new ArgumentException($"Batch {rgIdx} column '{col.Field.Name}' length ({col.Length}) does not match batch RowCount ({batch.RowCount}).");
            }
            if (col.Field.DataType.Id != exp.Field.DataType.Id || col.Field.IsNullable != exp.Field.IsNullable)
            {
                throw new ArgumentException($"Batch {rgIdx} column '{col.Field.Name}' schema mismatch.");
            }
            if (!col.Field.IsNullable && col.NullCount > 0)
            {
                throw new ArgumentException($"Non-nullable column '{col.Field.Name}' contains {col.NullCount} null values.");
            }
            if (col.NullCount < 0 || col.NullCount > col.Length)
            {
                throw new ArgumentException($"Column '{col.Field.Name}' has invalid NullCount={col.NullCount} for Length={col.Length}.");
            }
            if (col.NullCount > 0 && (col.NullBitmap.IsEmpty || col.NullBitmap.Length < ((col.Length + 7) >> 3)))
            {
                throw new ArgumentException($"Column '{col.Field.Name}' has NullCount={col.NullCount} but missing or truncated NullBitmap.");
            }
        }
    }

    private static void WriteFooter(Stream stream, FileMetaData fileMetadata, PooledBufferWriter bufferWriter)
    {
        bufferWriter.Reset();
        ParquetThriftCodec.WriteFileMetaData(bufferWriter, fileMetadata);
        stream.Write(bufferWriter.WrittenSpan);

        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenBytes, (uint)bufferWriter.WrittenCount);
        stream.Write(lenBytes);

        stream.Write(Magic);
        stream.Flush();
    }

    private static bool TryGetDirectPlainSpan(ArrowColumn col, out ReadOnlySpan<byte> span)
    {
        switch (col.Field.DataType.Id)
        {
            case ArrowTypeId.Boolean:
            {
                int byteLen = (col.Length + 7) >> 3;
                if (col.DataBuffer.Length < byteLen)
                {
                    throw new ArgumentException($"Boolean column '{col.Field.Name}' DataBuffer is shorter than {byteLen} bytes.");
                }
                span = col.DataBuffer.Span[..byteLen];
                return true;
            }
            case ArrowTypeId.Int32:
            case ArrowTypeId.UInt32:
            case ArrowTypeId.Float:
            case ArrowTypeId.Date32:
            case ArrowTypeId.Int64:
            case ArrowTypeId.UInt64:
            case ArrowTypeId.Double:
            case ArrowTypeId.Date64:
            case ArrowTypeId.Timestamp:
            case ArrowTypeId.Duration:
            case ArrowTypeId.Time64:
            {
                int byteLen = checked(col.Length * col.Field.DataType.ByteWidth);
                if (col.DataBuffer.Length < byteLen)
                {
                    throw new ArgumentException($"Column '{col.Field.Name}' DataBuffer ({col.DataBuffer.Length}) is shorter than {byteLen} bytes.");
                }
                span = col.DataBuffer.Span[..byteLen];
                return true;
            }
            default:
                span = ReadOnlySpan<byte>.Empty;
                return false;
        }
    }

    private static void EncodeFlatV1ColumnPage(ArrowColumn col, PooledBufferWriter writer)
    {
        int rowCount = col.Length;
        int nonNullCount = rowCount;
        uint[]? rentedDefLevels = null;

        try
        {
            Span<uint> defLevels = Span<uint>.Empty;
            if (col.Field.IsNullable)
            {
                if (rowCount == 0)
                {
                    Span<byte> zeroLen = writer.GetSpan(4);
                    BinaryPrimitives.WriteInt32LittleEndian(zeroLen, 0);
                    writer.Advance(4);
                    return;
                }

                rentedDefLevels = ArrayPool<uint>.Shared.Rent(rowCount);
                defLevels = rentedDefLevels.AsSpan(0, rowCount);

                if (col.NullCount == 0 || col.NullBitmap.IsEmpty)
                {
                    defLevels.Fill(1u);
                    nonNullCount = rowCount;
                }
                else
                {
                    nonNullCount = 0;
                    for (int i = 0; i < rowCount; i++)
                    {
                        bool isNull = col.IsNull(i);
                        defLevels[i] = isNull ? 0u : 1u;
                        if (!isNull) nonNullCount++;
                    }
                }

                int maxRleBytes = ParquetRleCodec.GetMaxEncodedLength(rowCount, 1);
                Span<byte> rleDst = writer.GetSpan(4 + maxRleBytes);
                int rleLen = ParquetRleCodec.Encode(defLevels, 1, rleDst[4..]);
                BinaryPrimitives.WriteInt32LittleEndian(rleDst[..4], rleLen);
                writer.Advance(4 + rleLen);
            }

            if (nonNullCount == 0) return;

            EncodePlainValues(col, defLevels, maxDefLevel: 1u, nonNullCount, writer);
        }
        finally
        {
            if (rentedDefLevels != null) ArrayPool<uint>.Shared.Return(rentedDefLevels);
        }
    }
}
