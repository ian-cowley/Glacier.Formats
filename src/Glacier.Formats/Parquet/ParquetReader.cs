namespace Glacier.Formats.Parquet;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;

/// <summary>
/// High-performance Apache Parquet v1/v2 reader supporting <see cref="CompressionCodec.Uncompressed"/>,
/// <see cref="CompressionCodec.Snappy"/>, <see cref="CompressionCodec.Gzip"/>, <see cref="CompressionCodec.Brotli"/>,
/// <see cref="CompressionCodec.Lz4"/>, <see cref="CompressionCodec.Lz4Raw"/>, and <see cref="CompressionCodec.Zstd"/>;
/// encodings <c>PLAIN</c>, <c>RLE_DICTIONARY</c>/<c>PLAIN_DICTIONARY</c>, <c>DELTA_BINARY_PACKED</c>,
/// <c>DELTA_LENGTH_BYTE_ARRAY</c>, <c>DELTA_BYTE_ARRAY</c>, <c>BYTE_STREAM_SPLIT</c>, and <c>RLE</c>;
/// <see cref="PageType.DataPage"/> &amp; <see cref="PageType.DataPageV2"/>; nested <c>Struct</c>/<c>List</c>/<c>Map</c>;
/// and row-group / page-index / Bloom-filter predicate pruning.
/// </summary>
public static partial class ParquetReader
{
    private static ReadOnlySpan<byte> Magic => "PAR1"u8;

    /// <summary>Maximum allowed byte length for Parquet footer, page index, or Bloom filter metadata.</summary>
    internal const int MaxMetadataBytes = 64 * 1024 * 1024;

    /// <summary>Reads a Parquet file from <paramref name="filePath"/> into an <see cref="ArrowRecordBatch"/>.</summary>
    public static ArrowRecordBatch ReadFile(string filePath)
        => ReadFile(filePath, options: null);

    /// <summary>Reads a Parquet file from <paramref name="filePath"/> with optional projection and predicate pruning.</summary>
    public static ArrowRecordBatch ReadFile(string filePath, ParquetReadOptions? options)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadStream(fs, options);
    }

    /// <summary>Reads a Parquet payload from an in-memory <see cref="ReadOnlyMemory{Byte}"/> buffer.</summary>
    public static ArrowRecordBatch ReadBytes(ReadOnlyMemory<byte> memory)
        => ReadBytes(memory, options: null);

    /// <summary>Reads a Parquet payload from <paramref name="memory"/> with optional projection and predicate pruning.</summary>
    public static ArrowRecordBatch ReadBytes(ReadOnlyMemory<byte> memory, ParquetReadOptions? options)
    {
        using var ms = new ReadOnlyMemoryStream(memory);
        return ReadStream(ms, options);
    }

    /// <summary>Reads a Parquet file from a seekable <see cref="Stream"/> into an <see cref="ArrowRecordBatch"/>.</summary>
    public static ArrowRecordBatch ReadStream(Stream stream)
        => ReadStream(stream, options: null);

    /// <summary>Inspects Parquet footer metadata and schema without decoding column pages.</summary>
    public static ParquetFileMetadataInfo InspectMetadata(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return InspectMetadata(fs);
    }

    /// <summary>Inspects Parquet footer metadata and schema from an in-memory buffer.</summary>
    public static ParquetFileMetadataInfo InspectMetadata(ReadOnlyMemory<byte> memory)
    {
        using var ms = new ReadOnlyMemoryStream(memory);
        return InspectMetadata(ms);
    }

    /// <summary>Inspects Parquet footer metadata and schema from a seekable stream.</summary>
    public static ParquetFileMetadataInfo InspectMetadata(Stream stream)
    {
        FileMetaData fileMeta = ReadFooterMetaData(stream);
        var tree = ParquetSchemaTree.FromFileMetaData(fileMeta.Schema);
        return new ParquetFileMetadataInfo(fileMeta, tree.ArrowSchema, fileMeta.RowGroups.Count);
    }

    /// <summary>Reads a <see cref="ColumnIndex"/> referenced by <paramref name="chunk"/>, or <c>null</c> if absent.</summary>
    public static ColumnIndex? ReadColumnIndex(Stream stream, ColumnChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(chunk);
        if (!chunk.ColumnIndexOffset.HasValue || !chunk.ColumnIndexLength.HasValue || chunk.ColumnIndexLength.Value <= 0)
        {
            return null;
        }

        long offset = chunk.ColumnIndexOffset.Value;
        int length = chunk.ColumnIndexLength.Value;
        ValidateMetadataSlice(stream, offset, length, "ColumnIndex");

        byte[] buf = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Seek(offset, SeekOrigin.Begin);
            Span<byte> span = buf.AsSpan(0, length);
            stream.ReadExactly(span);
            return ParquetThriftCodec.ReadColumnIndex(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>Reads an <see cref="OffsetIndex"/> referenced by <paramref name="chunk"/>, or <c>null</c> if absent.</summary>
    public static OffsetIndex? ReadOffsetIndex(Stream stream, ColumnChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(chunk);
        if (!chunk.OffsetIndexOffset.HasValue || !chunk.OffsetIndexLength.HasValue || chunk.OffsetIndexLength.Value <= 0)
        {
            return null;
        }

        long offset = chunk.OffsetIndexOffset.Value;
        int length = chunk.OffsetIndexLength.Value;
        ValidateMetadataSlice(stream, offset, length, "OffsetIndex");

        byte[] buf = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Seek(offset, SeekOrigin.Begin);
            Span<byte> span = buf.AsSpan(0, length);
            stream.ReadExactly(span);
            return ParquetThriftCodec.ReadOffsetIndex(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>Reads a Split Block <see cref="ParquetBloomFilter"/> referenced by <paramref name="chunk"/>, or <c>null</c> if absent.</summary>
    public static ParquetBloomFilter? ReadBloomFilter(Stream stream, ColumnChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(chunk);
        var meta = chunk.MetaData;
        if (meta == null || !meta.BloomFilterOffset.HasValue || meta.BloomFilterOffset.Value <= 0)
        {
            return null;
        }

        long offset = meta.BloomFilterOffset.Value;
        if (stream.CanSeek && offset >= stream.Length)
        {
            throw new InvalidDataException($"Invalid Parquet BloomFilter offset ({offset}) beyond stream length ({stream.Length}).");
        }

        stream.Seek(offset, SeekOrigin.Begin);
        var thriftReader = new ThriftCompactReader(stream);
        var header = ParquetThriftCodec.ReadBloomFilterHeader(thriftReader);
        if (header.Algorithm != BloomFilterAlgorithm.SplitBlock ||
            header.Hash != BloomFilterHash.XxHash ||
            header.Compression != BloomFilterCompression.Uncompressed ||
            header.NumBytes <= 0)
        {
            return null;
        }

        ValidateMetadataSlice(stream, stream.Position, header.NumBytes, "BloomFilter");

        byte[] bitset = ArrayPool<byte>.Shared.Rent(header.NumBytes);
        try
        {
            Span<byte> span = bitset.AsSpan(0, header.NumBytes);
            stream.ReadExactly(span);
            return ParquetBloomFilter.FromBitset(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bitset);
        }
    }

    private static void ValidateMetadataSlice(Stream stream, long offset, int length, string label)
    {
        if (length <= 0 || length > MaxMetadataBytes)
        {
            throw new InvalidDataException($"Invalid Parquet {label} length ({length}); must be between 1 and {MaxMetadataBytes} bytes.");
        }
        if (stream.CanSeek)
        {
            long streamLen = stream.Length;
            if (offset < 0 || offset > streamLen || length > streamLen - offset)
            {
                throw new InvalidDataException($"Parquet {label} slice (offset={offset}, length={length}) exceeds stream length ({streamLen}).");
            }
        }
    }

    /// <summary>Reads a Parquet file from a seekable <see cref="Stream"/> with optional projection and predicate pruning.</summary>
    public static ArrowRecordBatch ReadStream(Stream stream, ParquetReadOptions? options)
    {
        FileMetaData fileMeta = ReadFooterMetaData(stream);

        if (fileMeta.RowGroups.Count == 0 || fileMeta.Schema.Count <= 1)
        {
            return new ArrowRecordBatch(new ArrowSchema([]), 0, []);
        }

        var schemaTree = ParquetSchemaTree.FromFileMetaData(fileMeta.Schema);
        var fullSchema = schemaTree.ArrowSchema;
        int totalDeclaredRows = checked((int)fileMeta.NumRows);
        if (totalDeclaredRows < 0)
        {
            throw new InvalidDataException($"Invalid negative Parquet NumRows: {totalDeclaredRows}.");
        }

        long rgRowSum = 0;
        for (int rgIdx = 0; rgIdx < fileMeta.RowGroups.Count; rgIdx++)
        {
            var rg = fileMeta.RowGroups[rgIdx];
            if (rg.NumRows < 0)
            {
                throw new InvalidDataException($"RowGroup {rgIdx} has negative NumRows: {rg.NumRows}.");
            }
            if (rg.Columns.Count < schemaTree.Leaves.Count)
            {
                throw new InvalidDataException($"RowGroup {rgIdx} column count ({rg.Columns.Count}) is less than schema leaf count ({schemaTree.Leaves.Count}).");
            }
            rgRowSum = checked(rgRowSum + rg.NumRows);
        }

        if (rgRowSum != totalDeclaredRows)
        {
            throw new InvalidDataException($"Sum of RowGroup NumRows ({rgRowSum}) does not match FileMetaData.NumRows ({totalDeclaredRows}).");
        }

        // Resolve projection
        List<int> selectedTopIndices;
        ArrowSchema outputSchema;
        if (options?.Columns is { Count: > 0 } requestedCols)
        {
            selectedTopIndices = new List<int>(requestedCols.Count);
            var outFields = new List<ArrowField>(requestedCols.Count);
            for (int i = 0; i < requestedCols.Count; i++)
            {
                int idx = fullSchema.GetFieldIndex(requestedCols[i]);
                if (idx < 0)
                {
                    throw new KeyNotFoundException($"Projected column '{requestedCols[i]}' not found in Parquet schema.");
                }
                selectedTopIndices.Add(idx);
                outFields.Add(fullSchema.GetField(idx));
            }
            outputSchema = new ArrowSchema(outFields);
        }
        else
        {
            selectedTopIndices = new List<int>(schemaTree.TopLevelNodes.Count);
            for (int i = 0; i < schemaTree.TopLevelNodes.Count; i++) selectedTopIndices.Add(i);
            outputSchema = fullSchema;
        }

        // Row-group and page-index pruning
        var activeRowGroups = new List<(RowGroup RowGroup, HashSet<int>? SurvivingPagesIfAligned)>(fileMeta.RowGroups.Count);
        int outputTotalRows = 0;

        for (int rgIdx = 0; rgIdx < fileMeta.RowGroups.Count; rgIdx++)
        {
            var rg = fileMeta.RowGroups[rgIdx];
            if (options?.Predicate != null)
            {
                bool keepRg = EvaluateRowGroupPredicate(stream, schemaTree, rg, options.Predicate, options.UseBloomFilters);
                if (!keepRg)
                {
                    continue;
                }

                if (options.UsePageIndex && schemaTree.IsFlat)
                {
                    var pageResult = EvaluatePageIndexPruning(stream, schemaTree, rg, selectedTopIndices, options.Predicate);
                    if (pageResult.SkipEntireRowGroup)
                    {
                        continue;
                    }
                    if (pageResult.AlignedSurvivingPages != null)
                    {
                        activeRowGroups.Add((rg, pageResult.AlignedSurvivingPages));
                        outputTotalRows = checked(outputTotalRows + pageResult.AlignedSurvivingRowCount);
                        continue;
                    }
                }
            }

            activeRowGroups.Add((rg, null));
            outputTotalRows = checked(outputTotalRows + (int)rg.NumRows);
        }

        if (activeRowGroups.Count == 0)
        {
            var emptyCols = new ArrowColumn[outputSchema.FieldCount];
            for (int c = 0; c < outputSchema.FieldCount; c++)
            {
                emptyCols[c] = BuildEmptyArrowColumn(outputSchema.GetField(c));
            }
            return new ArrowRecordBatch(outputSchema, 0, emptyCols);
        }

        // Flat fast path when all selected top-level nodes are flat leaves (MaxRepLevel == 0 && MaxDefLevel <= 1)
        bool allSelectedFlat = true;
        for (int i = 0; i < selectedTopIndices.Count; i++)
        {
            var node = schemaTree.TopLevelNodes[selectedTopIndices[i]];
            if (node.Kind != ParquetNodeKind.Leaf || node.MaxRepLevel > 0 || node.MaxDefLevel > 1)
            {
                allSelectedFlat = false;
                break;
            }
        }

        if (allSelectedFlat)
        {
            var columns = new ArrowColumn[selectedTopIndices.Count];
            for (int i = 0; i < selectedTopIndices.Count; i++)
            {
                var node = schemaTree.TopLevelNodes[selectedTopIndices[i]];
                columns[i] = DecodeFlatLeafColumnAcrossRowGroups(stream, activeRowGroups, node, outputTotalRows);
            }
            return new ArrowRecordBatch(outputSchema, outputTotalRows, columns);
        }

        // Nested Dremel materialization per row group, then concatenate if multiple row groups
        if (activeRowGroups.Count == 1)
        {
            var rg = activeRowGroups[0].RowGroup;
            var cols = MaterializeNestedRowGroup(stream, schemaTree, selectedTopIndices, rg);
            return new ArrowRecordBatch(outputSchema, (int)rg.NumRows, cols);
        }

        var perRgBatches = new List<ArrowRecordBatch>(activeRowGroups.Count);
        for (int r = 0; r < activeRowGroups.Count; r++)
        {
            var rg = activeRowGroups[r].RowGroup;
            var cols = MaterializeNestedRowGroup(stream, schemaTree, selectedTopIndices, rg);
            perRgBatches.Add(new ArrowRecordBatch(outputSchema, (int)rg.NumRows, cols));
        }
        return ConcatenateBatches(outputSchema, perRgBatches, outputTotalRows);
    }

    private static FileMetaData ReadFooterMetaData(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (stream.Length < 12)
        {
            throw new InvalidDataException("Stream too small to be a valid Parquet file.");
        }

        stream.Seek(0, SeekOrigin.Begin);
        Span<byte> headMagic = stackalloc byte[4];
        stream.ReadExactly(headMagic);
        if (!headMagic.SequenceEqual(Magic))
        {
            throw new InvalidDataException("Invalid Parquet file: header magic 'PAR1' mismatch.");
        }

        stream.Seek(stream.Length - 8, SeekOrigin.Begin);
        Span<byte> footer = stackalloc byte[8];
        stream.ReadExactly(footer);

        if (!footer.Slice(4, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("Invalid Parquet file: footer magic 'PAR1' mismatch.");
        }

        uint metaLen = BinaryPrimitives.ReadUInt32LittleEndian(footer[..4]);
        long metaOffset = stream.Length - 8 - metaLen;
        if (metaOffset < 4 || metaLen > (uint)MaxMetadataBytes)
        {
            throw new InvalidDataException("Invalid Parquet metadata length.");
        }

        stream.Seek(metaOffset, SeekOrigin.Begin);
        byte[] metaBytes = ArrayPool<byte>.Shared.Rent((int)metaLen);
        try
        {
            Span<byte> metaSpan = metaBytes.AsSpan(0, (int)metaLen);
            stream.ReadExactly(metaSpan);
            return ParquetThriftCodec.ReadFileMetaData(metaSpan);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(metaBytes);
        }
    }
}
