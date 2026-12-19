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

public static partial class ParquetReader
{
    private static bool EvaluateRowGroupPredicate(
        Stream stream,
        ParquetSchemaTree tree,
        RowGroup rg,
        ParquetPredicate predicate,
        bool useBloomFilters)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        predicate.CollectReferencedColumns(referenced);

        var cache = new Dictionary<string, (ParquetType Type, bool IsUnsigned, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?>(StringComparer.OrdinalIgnoreCase);

        foreach (string colName in referenced)
        {
            ParquetSchemaNode? leaf = FindLeafByColumnName(tree, colName);
            if (leaf == null || leaf.LeafIndex < 0 || leaf.LeafIndex >= rg.Columns.Count)
            {
                cache[colName] = null;
                continue;
            }

            var chunk = rg.Columns[leaf.LeafIndex];
            var meta = chunk.MetaData;
            if (meta == null)
            {
                cache[colName] = null;
                continue;
            }

            bool isUnsigned = leaf.ArrowField.DataType.Id is ArrowTypeId.UInt8 or ArrowTypeId.UInt16 or ArrowTypeId.UInt32 or ArrowTypeId.UInt64;
            ParquetBloomFilter? bloom = useBloomFilters ? ReadBloomFilter(stream, chunk) : null;
            cache[colName] = (leaf.PhysicalType, isUnsigned, meta.Statistics, bloom);
        }

        return predicate.MayMatchStats(name => cache.TryGetValue(name, out var val) ? val : null);
    }

    private readonly struct PageIndexPruneResult
    {
        public bool SkipEntireRowGroup { get; init; }
        public HashSet<int>? AlignedSurvivingPages { get; init; }
        public int AlignedSurvivingRowCount { get; init; }
    }

    private static PageIndexPruneResult EvaluatePageIndexPruning(
        Stream stream,
        ParquetSchemaTree tree,
        RowGroup rg,
        List<int> selectedTopIndices,
        ParquetPredicate predicate)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        predicate.CollectReferencedColumns(referenced);

        List<PageLocation>? referenceLocations = null;
        bool[]? pageMatches = null;

        foreach (string colName in referenced)
        {
            ParquetSchemaNode? leaf = FindLeafByColumnName(tree, colName);
            if (leaf == null || leaf.LeafIndex < 0 || leaf.LeafIndex >= rg.Columns.Count) continue;

            var chunk = rg.Columns[leaf.LeafIndex];
            ColumnIndex? colIdx = ReadColumnIndex(stream, chunk);
            OffsetIndex? offIdx = ReadOffsetIndex(stream, chunk);
            if (colIdx == null || offIdx == null || colIdx.NullPages.Count == 0 || colIdx.NullPages.Count != offIdx.PageLocations.Count)
            {
                continue;
            }

            int pageCount = offIdx.PageLocations.Count;
            if (referenceLocations == null)
            {
                referenceLocations = offIdx.PageLocations;
                pageMatches = new bool[pageCount];
                Array.Fill(pageMatches, true);
            }
            else if (!PageLocationsAligned(referenceLocations, offIdx.PageLocations))
            {
                // Page boundaries differ across predicate columns; skip page pruning safely
                return default;
            }

            bool isUnsigned = leaf.ArrowField.DataType.Id is ArrowTypeId.UInt8 or ArrowTypeId.UInt16 or ArrowTypeId.UInt32 or ArrowTypeId.UInt64;
            for (int p = 0; p < pageCount; p++)
            {
                if (!pageMatches![p]) continue;
                bool isNullPage = colIdx.NullPages[p];
                ReadOnlySpan<byte> minBytes = p < colIdx.MinValues.Count ? colIdx.MinValues[p] : ReadOnlySpan<byte>.Empty;
                ReadOnlySpan<byte> maxBytes = p < colIdx.MaxValues.Count ? colIdx.MaxValues[p] : ReadOnlySpan<byte>.Empty;
                if (!predicate.MayMatchPage(colName, leaf.PhysicalType, isUnsigned, minBytes, maxBytes, isNullPage))
                {
                    pageMatches[p] = false;
                }
            }
        }

        if (referenceLocations == null || pageMatches == null)
        {
            return default;
        }

        // Verify all selected projected columns share the exact same page row layout
        for (int i = 0; i < selectedTopIndices.Count; i++)
        {
            var node = tree.TopLevelNodes[selectedTopIndices[i]];
            if (node.LeafIndex < 0 || node.LeafIndex >= rg.Columns.Count) return default;
            OffsetIndex? projOff = ReadOffsetIndex(stream, rg.Columns[node.LeafIndex]);
            if (projOff == null || !PageLocationsAligned(referenceLocations, projOff.PageLocations))
            {
                return default;
            }
        }

        var surviving = new HashSet<int>();
        int survivingRows = 0;
        long rgRows = rg.NumRows;

        for (int p = 0; p < referenceLocations.Count; p++)
        {
            if (pageMatches[p])
            {
                surviving.Add(p);
                long startRow = referenceLocations[p].FirstRowIndex;
                long endRow = (p + 1 < referenceLocations.Count) ? referenceLocations[p + 1].FirstRowIndex : rgRows;
                survivingRows = checked(survivingRows + (int)(endRow - startRow));
            }
        }

        if (surviving.Count == 0)
        {
            return new PageIndexPruneResult { SkipEntireRowGroup = true };
        }

        if (surviving.Count == referenceLocations.Count)
        {
            return default;
        }

        return new PageIndexPruneResult
        {
            SkipEntireRowGroup = false,
            AlignedSurvivingPages = surviving,
            AlignedSurvivingRowCount = survivingRows
        };
    }

    private static bool PageLocationsAligned(List<PageLocation> a, List<PageLocation> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].FirstRowIndex != b[i].FirstRowIndex) return false;
        }
        return true;
    }

    private static ParquetSchemaNode? FindLeafByColumnName(ParquetSchemaTree tree, string colName)
    {
        for (int i = 0; i < tree.Leaves.Count; i++)
        {
            var leaf = tree.Leaves[i];
            if (string.Equals(leaf.Name, colName, StringComparison.OrdinalIgnoreCase) ||
                (leaf.PathInSchema.Count > 0 && string.Equals(string.Join('.', leaf.PathInSchema), colName, StringComparison.OrdinalIgnoreCase)))
            {
                return leaf;
            }
        }
        return null;
    }

    private static ArrowColumn DecodeFlatLeafColumnAcrossRowGroups(
        Stream stream,
        List<(RowGroup RowGroup, HashSet<int>? SurvivingPages)> activeRowGroups,
        ParquetSchemaNode leaf,
        int totalRows)
    {
        ArrowField field = leaf.ArrowField;
        bool isByteArray = field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary;
        bool isBool = field.DataType.Id == ArrowTypeId.Boolean;
        int elemWidth = field.EffectiveByteWidth;

        byte[]? nullBitmap = null;
        int totalNullCount = 0;
        int rowCursor = 0;

        byte[]? offsetsBytes = isByteArray ? GC.AllocateUninitializedArray<byte>(checked((totalRows + 1) * sizeof(int))) : null;
        using var stringDataWriter = isByteArray ? new PooledBufferWriter(Math.Max(totalRows * 8, 256)) : null;
        byte[]? boolBytes = isBool ? new byte[(totalRows + 7) >> 3] : null;
        byte[]? fixedBytes = (!isByteArray && !isBool && elemWidth > 0) ? new byte[checked(totalRows * elemWidth)] : null;

        var thriftReader = new ThriftCompactReader(stream);

        for (int rgIdx = 0; rgIdx < activeRowGroups.Count; rgIdx++)
        {
            var (rg, survivingPages) = activeRowGroups[rgIdx];
            int rgRows = checked((int)rg.NumRows);
            var chunk = rg.Columns[leaf.LeafIndex];
            var colMeta = chunk.MetaData ?? throw new InvalidDataException("Missing Parquet ColumnMetaData.");

            ParquetDictionaryTable? dictionary = null;
            if (colMeta.DictionaryPageOffset.HasValue &&
                colMeta.DictionaryPageOffset.Value >= 4 &&
                colMeta.DictionaryPageOffset.Value < colMeta.DataPageOffset)
            {
                stream.Seek(colMeta.DictionaryPageOffset.Value, SeekOrigin.Begin);
                var dictHeader = ParquetThriftCodec.ReadPageHeader(thriftReader);
                if (dictHeader.Type != PageType.DictionaryPage || dictHeader.DictionaryPageHeader == null)
                {
                    throw new InvalidDataException($"Expected DictionaryPage at DictionaryPageOffset, got {dictHeader.Type}.");
                }
                dictionary = ReadDictionaryPage(stream, colMeta, leaf, dictHeader);
            }

            if (colMeta.DataPageOffset < 4 || colMeta.DataPageOffset >= stream.Length)
            {
                throw new InvalidDataException("Invalid Parquet DataPageOffset.");
            }

            stream.Seek(colMeta.DataPageOffset, SeekOrigin.Begin);
            int rgRowsRead = 0;
            int dataPageIdx = 0;

            while (rgRowsRead < rgRows)
            {
                var pageHeader = ParquetThriftCodec.ReadPageHeader(thriftReader);
                if (pageHeader.CompressedPageSize < 0 || pageHeader.UncompressedPageSize < 0)
                {
                    throw new InvalidDataException("Invalid negative Parquet page size.");
                }

                if (pageHeader.Type == PageType.DictionaryPage && pageHeader.DictionaryPageHeader != null)
                {
                    dictionary = ReadDictionaryPage(stream, colMeta, leaf, pageHeader);
                    continue;
                }

                bool isV2 = pageHeader.Type == PageType.DataPageV2 && pageHeader.DataPageHeaderV2 != null;
                if (!isV2 && (pageHeader.Type != PageType.DataPage || pageHeader.DataPageHeader == null))
                {
                    throw new InvalidDataException($"Expected DataPage or DataPageV2 header, got {pageHeader.Type}.");
                }

                int pageValues = isV2 ? pageHeader.DataPageHeaderV2!.NumValues : pageHeader.DataPageHeader!.NumValues;
                if (pageValues < 0 || (long)rgRowsRead + pageValues > rgRows)
                {
                    throw new InvalidDataException($"Invalid Parquet DataPage NumValues ({pageValues}) for remaining RowGroup rows ({rgRows - rgRowsRead}).");
                }

                int currentDataPageIdx = dataPageIdx++;
                if (survivingPages != null && !survivingPages.Contains(currentDataPageIdx))
                {
                    if (pageHeader.CompressedPageSize > 0)
                    {
                        stream.Seek(pageHeader.CompressedPageSize, SeekOrigin.Current);
                    }
                    rgRowsRead += pageValues;
                    continue;
                }

                int compSize = pageHeader.CompressedPageSize;
                int uncompSize = pageHeader.UncompressedPageSize;
                byte[]? compBuf = compSize > 0 ? ArrayPool<byte>.Shared.Rent(compSize) : null;
                byte[]? uncompBuf = null;

                try
                {
                    Span<byte> compSpan = compBuf != null ? compBuf.AsSpan(0, compSize) : Span<byte>.Empty;
                    if (compSize > 0)
                    {
                        stream.ReadExactly(compSpan);
                    }

                    ReadOnlySpan<byte> repDefAndValuesSpan;
                    ParquetEncoding encoding;
                    bool isCompressedV2 = false;
                    int repBytesLenV2 = 0;
                    int defBytesLenV2 = 0;

                    if (isV2)
                    {
                        var dph2 = pageHeader.DataPageHeaderV2!;
                        encoding = dph2.Encoding;
                        isCompressedV2 = dph2.IsCompressed && colMeta.Codec != CompressionCodec.Uncompressed;
                        repBytesLenV2 = dph2.RepetitionLevelsByteLength;
                        defBytesLenV2 = dph2.DefinitionLevelsByteLength;
                        if (repBytesLenV2 < 0 || defBytesLenV2 < 0 || (long)repBytesLenV2 + defBytesLenV2 > compSize)
                        {
                            throw new InvalidDataException("Invalid DataPageV2 level byte lengths.");
                        }
                        repDefAndValuesSpan = compSpan;
                    }
                    else
                    {
                        encoding = pageHeader.DataPageHeader!.Encoding;
                        if (colMeta.Codec == CompressionCodec.Uncompressed)
                        {
                            if (compSize != uncompSize)
                            {
                                throw new InvalidDataException("Uncompressed Parquet page size mismatch.");
                            }
                            repDefAndValuesSpan = compSpan;
                        }
                        else
                        {
                            uncompBuf = uncompSize > 0 ? ArrayPool<byte>.Shared.Rent(uncompSize) : null;
                            Span<byte> decompSpan = uncompBuf != null ? uncompBuf.AsSpan(0, uncompSize) : Span<byte>.Empty;
                            ParquetCompression.Decompress(colMeta.Codec, compSpan, decompSpan);
                            repDefAndValuesSpan = decompSpan;
                        }
                    }

                    ReadOnlySpan<byte> valuesSpan;
                    uint[]? defLevelsArr = null;
                    int pageNulls = 0;

                    try
                    {
                        if (isV2)
                        {
                            int cursor = repBytesLenV2; // flat fast-path has MaxRepLevel == 0
                            if (field.IsNullable && pageValues > 0)
                            {
                                defLevelsArr = ArrayPool<uint>.Shared.Rent(pageValues);
                                Span<uint> defLevels = defLevelsArr.AsSpan(0, pageValues);
                                if (defBytesLenV2 > 0)
                                {
                                    int decodedLevels = ParquetRleCodec.Decode(repDefAndValuesSpan.Slice(cursor, defBytesLenV2), 1, defLevels);
                                    if (decodedLevels != pageValues)
                                    {
                                        throw new InvalidDataException($"Parquet DataPageV2 definition level count mismatch: expected {pageValues}, decoded {decodedLevels}.");
                                    }
                                }
                                else
                                {
                                    defLevels.Fill(1u);
                                }
                                pageNulls = ApplyDefLevelsToNullBitmap(defLevels, pageValues, totalRows, rowCursor, ref nullBitmap, ref totalNullCount);
                            }
                            else if (nullBitmap != null && pageValues > 0)
                            {
                                MarkRangeValid(nullBitmap, rowCursor, pageValues);
                            }

                            int levelTotal = repBytesLenV2 + defBytesLenV2;
                            ReadOnlySpan<byte> rawVals = repDefAndValuesSpan.Slice(levelTotal);
                            if (isCompressedV2)
                            {
                                int uncompValSize = checked(uncompSize - levelTotal);
                                uncompBuf = uncompValSize > 0 ? ArrayPool<byte>.Shared.Rent(uncompValSize) : null;
                                Span<byte> decompVals = uncompBuf != null ? uncompBuf.AsSpan(0, uncompValSize) : Span<byte>.Empty;
                                ParquetCompression.Decompress(colMeta.Codec, rawVals, decompVals);
                                valuesSpan = decompVals;
                            }
                            else
                            {
                                valuesSpan = rawVals;
                            }
                        }
                        else
                        {
                            if (field.IsNullable)
                            {
                                if (pageHeader.DataPageHeader!.DefinitionLevelEncoding != ParquetEncoding.Rle)
                                {
                                    throw new NotSupportedException($"Unsupported Parquet definition level encoding '{pageHeader.DataPageHeader.DefinitionLevelEncoding}'.");
                                }

                                if (pageValues > 0)
                                {
                                    if (repDefAndValuesSpan.Length < 4)
                                    {
                                        throw new InvalidDataException("Truncated Parquet RLE definition level length prefix.");
                                    }

                                    int rleLen = BinaryPrimitives.ReadInt32LittleEndian(repDefAndValuesSpan[..4]);
                                    if (rleLen < 0 || 4L + rleLen > repDefAndValuesSpan.Length)
                                    {
                                        throw new InvalidDataException($"Invalid Parquet RLE definition level length ({rleLen}).");
                                    }

                                    defLevelsArr = ArrayPool<uint>.Shared.Rent(pageValues);
                                    Span<uint> defLevels = defLevelsArr.AsSpan(0, pageValues);
                                    int decodedLevels = ParquetRleCodec.Decode(repDefAndValuesSpan.Slice(4, rleLen), 1, defLevels);
                                    if (decodedLevels != pageValues)
                                    {
                                        throw new InvalidDataException($"Parquet definition level count mismatch: expected {pageValues}, decoded {decodedLevels}.");
                                    }

                                    pageNulls = ApplyDefLevelsToNullBitmap(defLevels, pageValues, totalRows, rowCursor, ref nullBitmap, ref totalNullCount);
                                    valuesSpan = repDefAndValuesSpan.Slice(4 + rleLen);
                                }
                                else
                                {
                                    valuesSpan = ReadOnlySpan<byte>.Empty;
                                }
                            }
                            else
                            {
                                if (nullBitmap != null && pageValues > 0)
                                {
                                    MarkRangeValid(nullBitmap, rowCursor, pageValues);
                                }
                                valuesSpan = repDefAndValuesSpan;
                            }
                        }

                        if (pageValues > 0)
                        {
                            int nonNullCount = pageValues - pageNulls;
                            ReadOnlySpan<uint> defSpan = (pageNulls > 0 && defLevelsArr != null)
                                ? defLevelsArr.AsSpan(0, pageValues)
                                : ReadOnlySpan<uint>.Empty;

                            DecodePageValues(
                                leaf,
                                field,
                                encoding,
                                isV2,
                                dictionary,
                                valuesSpan,
                                pageValues,
                                nonNullCount,
                                defSpan,
                                maxDefLevel: 1u,
                                rowCursor,
                                offsetsBytes,
                                stringDataWriter,
                                boolBytes,
                                fixedBytes);
                        }
                    }
                    finally
                    {
                        if (defLevelsArr != null) ArrayPool<uint>.Shared.Return(defLevelsArr);
                    }

                    rowCursor += pageValues;
                    rgRowsRead += pageValues;
                }
                finally
                {
                    if (uncompBuf != null) ArrayPool<byte>.Shared.Return(uncompBuf);
                    if (compBuf != null) ArrayPool<byte>.Shared.Return(compBuf);
                }
            }
        }

        ReadOnlyMemory<byte> nullMemory = totalNullCount > 0 ? nullBitmap! : ReadOnlyMemory<byte>.Empty;

        if (isByteArray)
        {
            MemoryMarshal.Cast<byte, int>(offsetsBytes!.AsSpan())[totalRows] = stringDataWriter!.WrittenCount;
            byte[] dataBytes = stringDataWriter.WrittenCount == 0 ? [] : stringDataWriter.WrittenSpan.ToArray();
            return new ArrowColumn(field, totalRows, totalNullCount, nullMemory, offsetsBytes!, dataBytes);
        }

        if (isBool)
        {
            return new ArrowColumn(field, totalRows, totalNullCount, nullMemory, ReadOnlyMemory<byte>.Empty, boolBytes!);
        }

        return new ArrowColumn(field, totalRows, totalNullCount, nullMemory, ReadOnlyMemory<byte>.Empty, fixedBytes!);
    }

    private static ParquetDictionaryTable ReadDictionaryPage(
        Stream stream,
        ColumnMetaData colMeta,
        ParquetSchemaNode leaf,
        PageHeader dictHeader)
    {
        int compSize = dictHeader.CompressedPageSize;
        int uncompSize = dictHeader.UncompressedPageSize;
        byte[]? compBuf = compSize > 0 ? ArrayPool<byte>.Shared.Rent(compSize) : null;
        byte[]? uncompBuf = null;

        try
        {
            Span<byte> compSpan = compBuf != null ? compBuf.AsSpan(0, compSize) : Span<byte>.Empty;
            if (compSize > 0) stream.ReadExactly(compSpan);

            ReadOnlySpan<byte> plainSpan;
            if (colMeta.Codec == CompressionCodec.Uncompressed)
            {
                plainSpan = compSpan;
            }
            else
            {
                uncompBuf = uncompSize > 0 ? ArrayPool<byte>.Shared.Rent(uncompSize) : null;
                Span<byte> decompSpan = uncompBuf != null ? uncompBuf.AsSpan(0, uncompSize) : Span<byte>.Empty;
                ParquetCompression.Decompress(colMeta.Codec, compSpan, decompSpan);
                plainSpan = decompSpan;
            }

            return ParquetDictionaryTable.Decode(
                leaf.PhysicalType,
                leaf.TypeLength,
                dictHeader.DictionaryPageHeader!.NumValues,
                plainSpan);
        }
        finally
        {
            if (uncompBuf != null) ArrayPool<byte>.Shared.Return(uncompBuf);
            if (compBuf != null) ArrayPool<byte>.Shared.Return(compBuf);
        }
    }

    private static int ApplyDefLevelsToNullBitmap(
        ReadOnlySpan<uint> defLevels,
        int pageValues,
        int totalRows,
        int rowCursor,
        ref byte[]? nullBitmap,
        ref int totalNullCount)
    {
        int pageNulls = 0;
        for (int r = 0; r < pageValues; r++)
        {
            uint lvl = defLevels[r];
            if (lvl > 1u)
            {
                throw new InvalidDataException($"Corrupt Parquet definition level {lvl} for max_definition_level=1.");
            }
            if (lvl == 0u) pageNulls++;
        }

        if (pageNulls > 0)
        {
            nullBitmap ??= AllocateBitmapWithLeadingOnes(totalRows, rowCursor);
            for (int r = 0; r < pageValues; r++)
            {
                if (defLevels[r] != 0u)
                {
                    int globalRow = rowCursor + r;
                    nullBitmap[globalRow >> 3] |= (byte)(1 << (globalRow & 7));
                }
            }
            totalNullCount += pageNulls;
        }
        else if (nullBitmap != null)
        {
            MarkRangeValid(nullBitmap, rowCursor, pageValues);
        }

        return pageNulls;
    }

    private static void DecodePageValues(
        ParquetSchemaNode leaf,
        ArrowField field,
        ParquetEncoding encoding,
        bool isV2,
        ParquetDictionaryTable? dictionary,
        ReadOnlySpan<byte> valuesSpan,
        int pageValues,
        int nonNullCount,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        byte[]? offsetsBytes,
        PooledBufferWriter? stringDataWriter,
        byte[]? boolBytes,
        byte[]? fixedBytes)
    {
        bool hasNulls = !defLevels.IsEmpty;

        switch (encoding)
        {
            case ParquetEncoding.Plain:
                DecodePlainValues(leaf, field, valuesSpan, pageValues, nonNullCount, defLevels, maxDefLevel, rowCursor, offsetsBytes, stringDataWriter, boolBytes, fixedBytes);
                return;

            case ParquetEncoding.RleDictionary:
            case ParquetEncoding.PlainDictionary:
            {
                if (dictionary == null)
                {
                    throw new InvalidDataException($"Parquet page uses {encoding} without a preceding DictionaryPage.");
                }
                DecodeDictionaryValues(dictionary, field, valuesSpan, pageValues, nonNullCount, defLevels, maxDefLevel, rowCursor, offsetsBytes, stringDataWriter, fixedBytes);
                return;
            }

            case ParquetEncoding.DeltaBinaryPacked:
                DecodeDeltaBinaryPackedValues(leaf, field, valuesSpan, pageValues, nonNullCount, defLevels, maxDefLevel, rowCursor, fixedBytes);
                return;

            case ParquetEncoding.DeltaLengthByteArray:
                if (offsetsBytes == null || stringDataWriter == null)
                {
                    throw new InvalidDataException("DELTA_LENGTH_BYTE_ARRAY is only valid for ByteArray columns.");
                }
                DeltaByteArrayCodec.DecodeLengthByteArray(
                    valuesSpan, nonNullCount, hasNulls, defLevels, maxDefLevel, rowCursor,
                    MemoryMarshal.Cast<byte, int>(offsetsBytes.AsSpan()), stringDataWriter);
                return;

            case ParquetEncoding.DeltaByteArray:
                if (offsetsBytes != null && stringDataWriter != null)
                {
                    DeltaByteArrayCodec.DecodeDeltaByteArray(
                        valuesSpan, nonNullCount, hasNulls, defLevels, maxDefLevel, rowCursor,
                        MemoryMarshal.Cast<byte, int>(offsetsBytes.AsSpan()), stringDataWriter);
                }
                else if (fixedBytes != null && leaf.PhysicalType == ParquetType.FixedLenByteArray)
                {
                    DeltaByteArrayCodec.DecodeDeltaFixedByteArray(
                        valuesSpan, nonNullCount, leaf.TypeLength, hasNulls, defLevels, maxDefLevel, rowCursor, fixedBytes);
                }
                else
                {
                    throw new NotSupportedException($"DELTA_BYTE_ARRAY not supported for physical type '{leaf.PhysicalType}'.");
                }
                return;

            case ParquetEncoding.ByteStreamSplit:
                DecodeByteStreamSplitValues(leaf, field, valuesSpan, pageValues, nonNullCount, defLevels, maxDefLevel, rowCursor, fixedBytes);
                return;

            case ParquetEncoding.Rle:
                if (field.DataType.Id == ArrowTypeId.Boolean)
                {
                    DecodeRleBooleanValues(valuesSpan, isV2, pageValues, nonNullCount, defLevels, maxDefLevel, rowCursor, boolBytes!);
                    return;
                }
                throw new NotSupportedException($"RLE value encoding is only supported for Boolean columns, not '{field.DataType.Id}'.");

            default:
                throw new NotSupportedException($"Unsupported Parquet page encoding '{encoding}'.");
        }
    }

    private static void DecodePlainValues(
        ParquetSchemaNode leaf,
        ArrowField field,
        ReadOnlySpan<byte> valuesSpan,
        int pageValues,
        int nonNullCount,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        byte[]? offsetsBytes,
        PooledBufferWriter? stringDataWriter,
        byte[]? boolBytes,
        byte[]? fixedBytes)
    {
        bool hasNulls = !defLevels.IsEmpty;

        if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
        {
            Span<int> offsets = MemoryMarshal.Cast<byte, int>(offsetsBytes!.AsSpan());
            int srcOffset = 0;

            for (int r = 0; r < pageValues; r++)
            {
                offsets[rowCursor + r] = stringDataWriter!.WrittenCount;
                if (hasNulls && defLevels[r] < maxDefLevel) continue;

                if (srcOffset + 4 > valuesSpan.Length)
                {
                    throw new InvalidDataException("Truncated PLAIN ByteArray length prefix in Parquet page.");
                }

                int len = BinaryPrimitives.ReadInt32LittleEndian(valuesSpan.Slice(srcOffset, 4));
                srcOffset += 4;
                if (len < 0 || (long)srcOffset + len > valuesSpan.Length)
                {
                    throw new InvalidDataException("Invalid PLAIN ByteArray element length in Parquet page.");
                }

                if (len > 0)
                {
                    Span<byte> dst = stringDataWriter.GetSpan(len);
                    valuesSpan.Slice(srcOffset, len).CopyTo(dst);
                    stringDataWriter.Advance(len);
                    srcOffset += len;
                }
            }
            return;
        }

        if (field.DataType.Id == ArrowTypeId.Boolean)
        {
            int neededBytes = (nonNullCount + 7) >> 3;
            if (valuesSpan.Length < neededBytes)
            {
                throw new InvalidDataException("Truncated Parquet boolean column page.");
            }

            if (!hasNulls && (rowCursor & 7) == 0)
            {
                valuesSpan[..neededBytes].CopyTo(boolBytes!.AsSpan(rowCursor >> 3));
                return;
            }

            int srcBit = 0;
            for (int r = 0; r < pageValues; r++)
            {
                if (hasNulls && defLevels[r] < maxDefLevel) continue;
                bool bit = (valuesSpan[srcBit >> 3] & (1 << (srcBit & 7))) != 0;
                srcBit++;
                if (bit)
                {
                    int globalRow = rowCursor + r;
                    boolBytes![globalRow >> 3] |= (byte)(1 << (globalRow & 7));
                }
            }
            return;
        }

        int dstWidth = field.EffectiveByteWidth;
        int srcWidth = GetPhysicalByteWidth(leaf);
        int neededFixed = checked(nonNullCount * srcWidth);
        if (valuesSpan.Length < neededFixed)
        {
            throw new InvalidDataException("Truncated Parquet fixed-width column page.");
        }

        if (srcWidth == dstWidth)
        {
            if (!hasNulls)
            {
                valuesSpan[..neededFixed].CopyTo(fixedBytes!.AsSpan(checked(rowCursor * dstWidth)));
                return;
            }

            int srcByte = 0;
            for (int r = 0; r < pageValues; r++)
            {
                if (defLevels[r] < maxDefLevel) continue;
                int dstByte = checked((rowCursor + r) * dstWidth);
                valuesSpan.Slice(srcByte, dstWidth).CopyTo(fixedBytes!.AsSpan(dstByte, dstWidth));
                srcByte += dstWidth;
            }
            return;
        }

        // Narrow integer unpacking (Int8/UInt8/Int16/UInt16 stored in Parquet INT32)
        int srcOff = 0;
        for (int r = 0; r < pageValues; r++)
        {
            if (hasNulls && defLevels[r] < maxDefLevel) continue;
            int v = BinaryPrimitives.ReadInt32LittleEndian(valuesSpan.Slice(srcOff, 4));
            srcOff += 4;
            WriteNarrowIntFromInt32(field.DataType.Id, fixedBytes!, rowCursor + r, v);
        }
    }

    private static void DecodeDictionaryValues(
        ParquetDictionaryTable dict,
        ArrowField field,
        ReadOnlySpan<byte> valuesSpan,
        int pageValues,
        int nonNullCount,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        byte[]? offsetsBytes,
        PooledBufferWriter? stringDataWriter,
        byte[]? fixedBytes)
    {
        bool hasNulls = !defLevels.IsEmpty;
        uint[]? rented = nonNullCount > 0 ? ArrayPool<uint>.Shared.Rent(nonNullCount) : null;
        try
        {
            Span<uint> indices = rented != null ? rented.AsSpan(0, nonNullCount) : Span<uint>.Empty;
            if (nonNullCount > 0)
            {
                dict.DecodeIndices(valuesSpan, nonNullCount, indices);
            }

            if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
            {
                Span<int> offsets = MemoryMarshal.Cast<byte, int>(offsetsBytes!.AsSpan());
                int valIdx = 0;
                for (int r = 0; r < pageValues; r++)
                {
                    offsets[rowCursor + r] = stringDataWriter!.WrittenCount;
                    if (hasNulls && defLevels[r] < maxDefLevel) continue;
                    ReadOnlySpan<byte> entry = dict.GetByteArrayEntry((int)indices[valIdx++]);
                    if (!entry.IsEmpty)
                    {
                        Span<byte> dst = stringDataWriter.GetSpan(entry.Length);
                        entry.CopyTo(dst);
                        stringDataWriter.Advance(entry.Length);
                    }
                }
                return;
            }

            int dstWidth = field.EffectiveByteWidth;
            int dictWidth = dict.FixedWidth;
            int vIdx = 0;
            for (int r = 0; r < pageValues; r++)
            {
                if (hasNulls && defLevels[r] < maxDefLevel) continue;
                int dictEntryIdx = (int)indices[vIdx++];
                if (dictWidth == dstWidth)
                {
                    dict.GetFixedEntry(dictEntryIdx).CopyTo(fixedBytes!.AsSpan(checked((rowCursor + r) * dstWidth), dstWidth));
                }
                else
                {
                    int val = BinaryPrimitives.ReadInt32LittleEndian(dict.GetFixedEntry(dictEntryIdx));
                    WriteNarrowIntFromInt32(field.DataType.Id, fixedBytes!, rowCursor + r, val);
                }
            }
        }
        finally
        {
            if (rented != null) ArrayPool<uint>.Shared.Return(rented);
        }
    }

    private static void DecodeDeltaBinaryPackedValues(
        ParquetSchemaNode leaf,
        ArrowField field,
        ReadOnlySpan<byte> valuesSpan,
        int pageValues,
        int nonNullCount,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        byte[]? fixedBytes)
    {
        if (nonNullCount == 0 || fixedBytes == null) return;
        bool hasNulls = !defLevels.IsEmpty;

        if (leaf.PhysicalType == ParquetType.Int32)
        {
            int dstWidth = field.EffectiveByteWidth;
            if (!hasNulls && dstWidth == 4)
            {
                Span<int> dst = MemoryMarshal.Cast<byte, int>(fixedBytes.AsSpan(rowCursor * 4, nonNullCount * 4));
                int decoded = DeltaBinaryPackedCodec.DecodeInt32(valuesSpan, dst, out _);
                if (decoded != nonNullCount)
                {
                    throw new InvalidDataException($"DELTA_BINARY_PACKED INT32 count mismatch: expected {nonNullCount}, got {decoded}.");
                }
                return;
            }

            int[] rented = ArrayPool<int>.Shared.Rent(nonNullCount);
            try
            {
                Span<int> vals = rented.AsSpan(0, nonNullCount);
                int decoded = DeltaBinaryPackedCodec.DecodeInt32(valuesSpan, vals, out _);
                if (decoded != nonNullCount)
                {
                    throw new InvalidDataException($"DELTA_BINARY_PACKED INT32 count mismatch: expected {nonNullCount}, got {decoded}.");
                }

                int vIdx = 0;
                for (int r = 0; r < pageValues; r++)
                {
                    if (hasNulls && defLevels[r] < maxDefLevel) continue;
                    int val = vals[vIdx++];
                    if (dstWidth == 4)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(fixedBytes.AsSpan((rowCursor + r) * 4, 4), val);
                    }
                    else
                    {
                        WriteNarrowIntFromInt32(field.DataType.Id, fixedBytes, rowCursor + r, val);
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(rented);
            }
            return;
        }

        if (leaf.PhysicalType == ParquetType.Int64)
        {
            if (!hasNulls)
            {
                Span<long> dst = MemoryMarshal.Cast<byte, long>(fixedBytes.AsSpan(rowCursor * 8, nonNullCount * 8));
                int decoded = DeltaBinaryPackedCodec.DecodeInt64(valuesSpan, dst, out _);
                if (decoded != nonNullCount)
                {
                    throw new InvalidDataException($"DELTA_BINARY_PACKED INT64 count mismatch: expected {nonNullCount}, got {decoded}.");
                }
                return;
            }

            long[] rented = ArrayPool<long>.Shared.Rent(nonNullCount);
            try
            {
                Span<long> vals = rented.AsSpan(0, nonNullCount);
                int decoded = DeltaBinaryPackedCodec.DecodeInt64(valuesSpan, vals, out _);
                if (decoded != nonNullCount)
                {
                    throw new InvalidDataException($"DELTA_BINARY_PACKED INT64 count mismatch: expected {nonNullCount}, got {decoded}.");
                }

                int vIdx = 0;
                for (int r = 0; r < pageValues; r++)
                {
                    if (defLevels[r] < maxDefLevel) continue;
                    BinaryPrimitives.WriteInt64LittleEndian(fixedBytes.AsSpan((rowCursor + r) * 8, 8), vals[vIdx++]);
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(rented);
            }
            return;
        }

        throw new NotSupportedException($"DELTA_BINARY_PACKED is not supported for physical type '{leaf.PhysicalType}'.");
    }

    private static void DecodeByteStreamSplitValues(
        ParquetSchemaNode leaf,
        ArrowField field,
        ReadOnlySpan<byte> valuesSpan,
        int pageValues,
        int nonNullCount,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        byte[]? fixedBytes)
    {
        if (nonNullCount == 0 || fixedBytes == null) return;
        bool hasNulls = !defLevels.IsEmpty;
        int width = GetPhysicalByteWidth(leaf);
        int dstWidth = field.EffectiveByteWidth;

        if (!hasNulls && width == dstWidth)
        {
            ByteStreamSplitCodec.Decode(valuesSpan, width, nonNullCount, fixedBytes.AsSpan(rowCursor * width, nonNullCount * width));
            return;
        }

        int rawLen = checked(nonNullCount * width);
        byte[] rented = ArrayPool<byte>.Shared.Rent(rawLen);
        try
        {
            Span<byte> decoded = rented.AsSpan(0, rawLen);
            ByteStreamSplitCodec.Decode(valuesSpan, width, nonNullCount, decoded);

            int vIdx = 0;
            for (int r = 0; r < pageValues; r++)
            {
                if (hasNulls && defLevels[r] < maxDefLevel) continue;
                if (width == dstWidth)
                {
                    decoded.Slice(vIdx * width, width).CopyTo(fixedBytes.AsSpan((rowCursor + r) * width, width));
                }
                else
                {
                    int v = BinaryPrimitives.ReadInt32LittleEndian(decoded.Slice(vIdx * 4, 4));
                    WriteNarrowIntFromInt32(field.DataType.Id, fixedBytes, rowCursor + r, v);
                }
                vIdx++;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void DecodeRleBooleanValues(
        ReadOnlySpan<byte> valuesSpan,
        bool isV2,
        int pageValues,
        int nonNullCount,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int rowCursor,
        byte[] boolBytes)
    {
        if (nonNullCount == 0) return;

        ReadOnlySpan<byte> rleStream;
        if (isV2)
        {
            rleStream = valuesSpan;
        }
        else
        {
            if (valuesSpan.Length < 4)
            {
                throw new InvalidDataException("Truncated RLE boolean length prefix.");
            }
            int len = BinaryPrimitives.ReadInt32LittleEndian(valuesSpan[..4]);
            if (len < 0 || 4L + len > valuesSpan.Length)
            {
                throw new InvalidDataException($"Invalid RLE boolean byte length {len}.");
            }
            rleStream = valuesSpan.Slice(4, len);
        }

        uint[] rented = ArrayPool<uint>.Shared.Rent(nonNullCount);
        try
        {
            Span<uint> vals = rented.AsSpan(0, nonNullCount);
            int decoded = ParquetRleCodec.Decode(rleStream, 1, vals);
            if (decoded != nonNullCount)
            {
                throw new InvalidDataException($"RLE boolean count mismatch: expected {nonNullCount}, decoded {decoded}.");
            }

            bool hasNulls = !defLevels.IsEmpty;
            int vIdx = 0;
            for (int r = 0; r < pageValues; r++)
            {
                if (hasNulls && defLevels[r] < maxDefLevel) continue;
                if (vals[vIdx++] != 0u)
                {
                    int g = rowCursor + r;
                    boolBytes[g >> 3] |= (byte)(1 << (g & 7));
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(rented);
        }
    }

    private static ArrowColumn[] MaterializeNestedRowGroup(
        Stream stream,
        ParquetSchemaTree schemaTree,
        List<int> selectedTopIndices,
        RowGroup rg)
    {
        var leafStreams = new DecodedLeafStream?[schemaTree.Leaves.Count];
        var neededLeaves = new HashSet<int>();
        for (int i = 0; i < selectedTopIndices.Count; i++)
        {
            var topNode = schemaTree.TopLevelNodes[selectedTopIndices[i]];
            for (int l = 0; l < topNode.LeafCount; l++)
            {
                neededLeaves.Add(topNode.FirstLeafIndex + l);
            }
        }

        foreach (int leafIdx in neededLeaves)
        {
            leafStreams[leafIdx] = DecodeNestedLeafChunk(stream, rg.Columns[leafIdx], schemaTree.Leaves[leafIdx], checked((int)rg.NumRows));
        }

        var result = new ArrowColumn[selectedTopIndices.Count];
        for (int i = 0; i < selectedTopIndices.Count; i++)
        {
            var topNode = schemaTree.TopLevelNodes[selectedTopIndices[i]];
            result[i] = DremelCodec.MaterializeNode(topNode, leafStreams!, checked((int)rg.NumRows));
        }
        return result;
    }

    private static DecodedLeafStream DecodeNestedLeafChunk(
        Stream stream,
        ColumnChunk chunk,
        ParquetSchemaNode leaf,
        int rgRows)
    {
        var colMeta = chunk.MetaData ?? throw new InvalidDataException("Missing Parquet ColumnMetaData.");
        int totalValuesInChunk = checked((int)colMeta.NumValues);

        var thriftReader = new ThriftCompactReader(stream);
        ParquetDictionaryTable? dictionary = null;
        if (colMeta.DictionaryPageOffset.HasValue &&
            colMeta.DictionaryPageOffset.Value >= 4 &&
            colMeta.DictionaryPageOffset.Value < colMeta.DataPageOffset)
        {
            stream.Seek(colMeta.DictionaryPageOffset.Value, SeekOrigin.Begin);
            var dictHeader = ParquetThriftCodec.ReadPageHeader(thriftReader);
            dictionary = ReadDictionaryPage(stream, colMeta, leaf, dictHeader);
        }

        stream.Seek(colMeta.DataPageOffset, SeekOrigin.Begin);

        uint[] repLevels = new uint[totalValuesInChunk];
        uint[] defLevels = new uint[totalValuesInChunk];

        ArrowField field = leaf.ArrowField;
        bool isByteArray = field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary;
        bool isBool = field.DataType.Id == ArrowTypeId.Boolean;
        int elemWidth = field.EffectiveByteWidth;

        byte[]? offsetsBytes = isByteArray ? GC.AllocateUninitializedArray<byte>((totalValuesInChunk + 1) * sizeof(int)) : null;
        using var stringWriter = isByteArray ? new PooledBufferWriter(Math.Max(totalValuesInChunk * 8, 256)) : null;
        byte[]? boolBytes = isBool ? new byte[(totalValuesInChunk + 7) >> 3] : null;
        byte[]? fixedBytes = (!isByteArray && !isBool && elemWidth > 0) ? new byte[checked(totalValuesInChunk * elemWidth)] : null;

        int repBitWidth = leaf.MaxRepLevel > 0 ? 32 - BitOperations.LeadingZeroCount((uint)leaf.MaxRepLevel) : 0;
        int defBitWidth = leaf.MaxDefLevel > 0 ? 32 - BitOperations.LeadingZeroCount((uint)leaf.MaxDefLevel) : 0;

        int valueCursor = 0;
        while (valueCursor < totalValuesInChunk)
        {
            var pageHeader = ParquetThriftCodec.ReadPageHeader(thriftReader);
            if (pageHeader.Type == PageType.DictionaryPage && pageHeader.DictionaryPageHeader != null)
            {
                dictionary = ReadDictionaryPage(stream, colMeta, leaf, pageHeader);
                continue;
            }

            bool isV2 = pageHeader.Type == PageType.DataPageV2 && pageHeader.DataPageHeaderV2 != null;
            if (!isV2 && (pageHeader.Type != PageType.DataPage || pageHeader.DataPageHeader == null))
            {
                throw new InvalidDataException($"Expected DataPage or DataPageV2, got {pageHeader.Type}.");
            }

            int pageValues = isV2 ? pageHeader.DataPageHeaderV2!.NumValues : pageHeader.DataPageHeader!.NumValues;
            int compSize = pageHeader.CompressedPageSize;
            int uncompSize = pageHeader.UncompressedPageSize;
            byte[]? compBuf = compSize > 0 ? ArrayPool<byte>.Shared.Rent(compSize) : null;
            byte[]? uncompBuf = null;

            try
            {
                Span<byte> compSpan = compBuf != null ? compBuf.AsSpan(0, compSize) : Span<byte>.Empty;
                if (compSize > 0) stream.ReadExactly(compSpan);

                ReadOnlySpan<byte> payload;
                if (isV2)
                {
                    payload = compSpan;
                }
                else if (colMeta.Codec == CompressionCodec.Uncompressed)
                {
                    payload = compSpan;
                }
                else
                {
                    uncompBuf = uncompSize > 0 ? ArrayPool<byte>.Shared.Rent(uncompSize) : null;
                    Span<byte> decomp = uncompBuf != null ? uncompBuf.AsSpan(0, uncompSize) : Span<byte>.Empty;
                    ParquetCompression.Decompress(colMeta.Codec, compSpan, decomp);
                    payload = decomp;
                }

                ReadOnlySpan<byte> valuesSpan;
                ParquetEncoding encoding;
                if (isV2)
                {
                    var dph2 = pageHeader.DataPageHeaderV2!;
                    encoding = dph2.Encoding;
                    int pos = 0;
                    if (repBitWidth > 0 && dph2.RepetitionLevelsByteLength > 0)
                    {
                        ParquetRleCodec.Decode(payload.Slice(pos, dph2.RepetitionLevelsByteLength), repBitWidth, repLevels.AsSpan(valueCursor, pageValues));
                    }
                    pos += dph2.RepetitionLevelsByteLength;

                    if (defBitWidth > 0 && dph2.DefinitionLevelsByteLength > 0)
                    {
                        ParquetRleCodec.Decode(payload.Slice(pos, dph2.DefinitionLevelsByteLength), defBitWidth, defLevels.AsSpan(valueCursor, pageValues));
                    }
                    else if (defBitWidth > 0)
                    {
                        defLevels.AsSpan(valueCursor, pageValues).Fill((uint)leaf.MaxDefLevel);
                    }
                    pos += dph2.DefinitionLevelsByteLength;

                    ReadOnlySpan<byte> rawVals = payload.Slice(pos);
                    if (dph2.IsCompressed && colMeta.Codec != CompressionCodec.Uncompressed)
                    {
                        int valUncompLen = checked(uncompSize - pos);
                        uncompBuf = valUncompLen > 0 ? ArrayPool<byte>.Shared.Rent(valUncompLen) : null;
                        Span<byte> decomp = uncompBuf != null ? uncompBuf.AsSpan(0, valUncompLen) : Span<byte>.Empty;
                        ParquetCompression.Decompress(colMeta.Codec, rawVals, decomp);
                        valuesSpan = decomp;
                    }
                    else
                    {
                        valuesSpan = rawVals;
                    }
                }
                else
                {
                    var dph = pageHeader.DataPageHeader!;
                    encoding = dph.Encoding;
                    int pos = 0;
                    if (repBitWidth > 0)
                    {
                        int repLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos, 4));
                        pos += 4;
                        ParquetRleCodec.Decode(payload.Slice(pos, repLen), repBitWidth, repLevels.AsSpan(valueCursor, pageValues));
                        pos += repLen;
                    }
                    if (defBitWidth > 0)
                    {
                        int defLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos, 4));
                        pos += 4;
                        ParquetRleCodec.Decode(payload.Slice(pos, defLen), defBitWidth, defLevels.AsSpan(valueCursor, pageValues));
                        pos += defLen;
                    }
                    valuesSpan = payload.Slice(pos);
                }

                int nonNullCount = 0;
                uint maxDef = (uint)leaf.MaxDefLevel;
                for (int i = 0; i < pageValues; i++)
                {
                    if (defLevels[valueCursor + i] == maxDef) nonNullCount++;
                }

                DecodePageValues(
                    leaf,
                    field,
                    encoding,
                    isV2,
                    dictionary,
                    valuesSpan,
                    pageValues,
                    nonNullCount,
                    defLevels.AsSpan(valueCursor, pageValues),
                    maxDef,
                    valueCursor,
                    offsetsBytes,
                    stringWriter,
                    boolBytes,
                    fixedBytes);

                valueCursor += pageValues;
            }
            finally
            {
                if (uncompBuf != null) ArrayPool<byte>.Shared.Return(uncompBuf);
                if (compBuf != null) ArrayPool<byte>.Shared.Return(compBuf);
            }
        }

        int[]? finalOffsets = null;
        byte[]? finalStringData = null;
        if (isByteArray)
        {
            finalOffsets = MemoryMarshal.Cast<byte, int>(offsetsBytes!.AsSpan()).ToArray();
            finalOffsets[totalValuesInChunk] = stringWriter!.WrittenCount;
            finalStringData = stringWriter.WrittenCount == 0 ? [] : stringWriter.WrittenSpan.ToArray();
        }

        return new DecodedLeafStream(
            leaf,
            repLevels,
            defLevels,
            totalValuesInChunk,
            isBool ? boolBytes : fixedBytes,
            finalOffsets,
            finalStringData);
    }

    private static ArrowRecordBatch ConcatenateBatches(ArrowSchema schema, List<ArrowRecordBatch> batches, int totalRows)
    {
        var cols = new ArrowColumn[schema.FieldCount];
        for (int c = 0; c < schema.FieldCount; c++)
        {
            var perRgCols = new ArrowColumn[batches.Count];
            for (int b = 0; b < batches.Count; b++) perRgCols[b] = batches[b].Columns[c];
            cols[c] = ConcatenateColumn(schema.GetField(c), perRgCols, totalRows);
        }
        return new ArrowRecordBatch(schema, totalRows, cols);
    }

    private static ArrowColumn ConcatenateColumn(ArrowField field, IReadOnlyList<ArrowColumn> parts, int totalRows)
    {
        byte[]? nullBitmap = null;
        int totalNulls = 0;
        int rowOff = 0;

        for (int p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            if (part.NullCount > 0)
            {
                nullBitmap ??= AllocateBitmapWithLeadingOnes(totalRows, rowOff);
                for (int r = 0; r < part.Length; r++)
                {
                    if (!part.IsNull(r))
                    {
                        int g = rowOff + r;
                        nullBitmap[g >> 3] |= (byte)(1 << (g & 7));
                    }
                }
                totalNulls += part.NullCount;
            }
            else if (nullBitmap != null)
            {
                MarkRangeValid(nullBitmap, rowOff, part.Length);
            }
            rowOff += part.Length;
        }

        ReadOnlyMemory<byte> nullMem = totalNulls > 0 ? nullBitmap! : ReadOnlyMemory<byte>.Empty;

        if (field.DataType.Id == ArrowTypeId.Struct)
        {
            var childCols = new ArrowColumn[field.Children.Count];
            for (int c = 0; c < childCols.Length; c++)
            {
                var childParts = new ArrowColumn[parts.Count];
                for (int p = 0; p < parts.Count; p++) childParts[p] = parts[p].Children[c];
                childCols[c] = ConcatenateColumn(field.Children[c], childParts, totalRows);
            }
            return new ArrowColumn(field, totalRows, totalNulls, nullMem, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, childCols);
        }

        if (field.DataType.Id is ArrowTypeId.List or ArrowTypeId.Map)
        {
            int[] offsets = GC.AllocateUninitializedArray<int>(totalRows + 1);
            var childParts = new List<ArrowColumn>(parts.Count);
            int curOffset = 0;
            int dstRow = 0;
            int totalChildLen = 0;

            for (int p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                if (part.Children.Count > 0)
                {
                    childParts.Add(part.Children[0]);
                    totalChildLen += part.Children[0].Length;
                }
                for (int r = 0; r < part.Length; r++)
                {
                    offsets[dstRow++] = curOffset;
                    curOffset += part.GetListRange(r).Count;
                }
            }
            offsets[totalRows] = curOffset;
            ArrowColumn child = ConcatenateColumn(field.Children[0], childParts, totalChildLen);
            return new ArrowColumn(field, totalRows, totalNulls, nullMem, MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(), ReadOnlyMemory<byte>.Empty, [child]);
        }

        if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
        {
            int[] offsets = GC.AllocateUninitializedArray<int>(totalRows + 1);
            using var writer = new PooledBufferWriter(Math.Max(totalRows * 8, 256));
            int dstRow = 0;
            for (int p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                for (int r = 0; r < part.Length; r++)
                {
                    offsets[dstRow++] = writer.WrittenCount;
                    var bytes = part.GetBytes(r);
                    if (!bytes.IsEmpty)
                    {
                        Span<byte> dst = writer.GetSpan(bytes.Length);
                        bytes.CopyTo(dst);
                        writer.Advance(bytes.Length);
                    }
                }
            }
            offsets[totalRows] = writer.WrittenCount;
            return new ArrowColumn(field, totalRows, totalNulls, nullMem, MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(), writer.WrittenCount == 0 ? [] : writer.WrittenSpan.ToArray());
        }

        if (field.DataType.Id == ArrowTypeId.Boolean)
        {
            byte[] bools = new byte[(totalRows + 7) >> 3];
            int dstRow = 0;
            for (int p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                for (int r = 0; r < part.Length; r++)
                {
                    if (part.GetBoolean(r)) bools[dstRow >> 3] |= (byte)(1 << (dstRow & 7));
                    dstRow++;
                }
            }
            return new ArrowColumn(field, totalRows, totalNulls, nullMem, ReadOnlyMemory<byte>.Empty, bools);
        }

        int width = field.EffectiveByteWidth;
        byte[] data = new byte[checked(totalRows * width)];
        int byteOff = 0;
        for (int p = 0; p < parts.Count; p++)
        {
            int len = parts[p].Length * width;
            if (len > 0)
            {
                parts[p].DataBuffer.Span[..len].CopyTo(data.AsSpan(byteOff, len));
                byteOff += len;
            }
        }
        return new ArrowColumn(field, totalRows, totalNulls, nullMem, ReadOnlyMemory<byte>.Empty, data);
    }

    private static ArrowColumn BuildEmptyArrowColumn(ArrowField field)
    {
        if (field.DataType.Id == ArrowTypeId.Struct)
        {
            var children = new ArrowColumn[field.Children.Count];
            for (int i = 0; i < children.Length; i++) children[i] = BuildEmptyArrowColumn(field.Children[i]);
            return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, children);
        }
        if (field.DataType.Id is ArrowTypeId.List or ArrowTypeId.Map)
        {
            var child = field.Children.Count > 0 ? BuildEmptyArrowColumn(field.Children[0]) : BuildEmptyArrowColumn(new ArrowField("item", ArrowType.Int32));
            return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty, [child]);
        }
        if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
        {
            return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty);
        }
        return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
    }

    private static int GetPhysicalByteWidth(ParquetSchemaNode leaf) => leaf.PhysicalType switch
    {
        ParquetType.Boolean => 1,
        ParquetType.Int32 or ParquetType.Float => 4,
        ParquetType.Int64 or ParquetType.Double => 8,
        ParquetType.Int96 => 12,
        ParquetType.FixedLenByteArray => leaf.TypeLength > 0 ? leaf.TypeLength : leaf.ArrowField.EffectiveByteWidth,
        _ => leaf.ArrowField.EffectiveByteWidth
    };

    private static void WriteNarrowIntFromInt32(ArrowTypeId typeId, byte[] dst, int row, int value)
    {
        switch (typeId)
        {
            case ArrowTypeId.Int8:
                dst[row] = unchecked((byte)(sbyte)value);
                break;
            case ArrowTypeId.UInt8:
                dst[row] = unchecked((byte)value);
                break;
            case ArrowTypeId.Int16:
                BinaryPrimitives.WriteInt16LittleEndian(dst.AsSpan(row * 2, 2), unchecked((short)value));
                break;
            case ArrowTypeId.UInt16:
                BinaryPrimitives.WriteUInt16LittleEndian(dst.AsSpan(row * 2, 2), unchecked((ushort)value));
                break;
        }
    }

    private static byte[] AllocateBitmapWithLeadingOnes(int totalRows, int validPrefixRows)
    {
        byte[] bitmap = new byte[(totalRows + 7) >> 3];
        MarkRangeValid(bitmap, 0, validPrefixRows);
        return bitmap;
    }

    private static void MarkRangeValid(byte[] bitmap, int startRow, int count)
    {
        for (int i = 0; i < count; i++)
        {
            int row = startRow + i;
            bitmap[row >> 3] |= (byte)(1 << (row & 7));
        }
    }
}
