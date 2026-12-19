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

public static partial class ParquetWriter
{
    private sealed class PendingIndexOrBloom
    {
        public ColumnChunk Chunk { get; init; } = null!;
        public ColumnIndex? ColumnIndex { get; init; }
        public OffsetIndex? OffsetIndex { get; init; }
        public ParquetBloomFilter? BloomFilter { get; init; }
    }

    private static void WriteAdvancedStream(
        Stream stream,
        IReadOnlyList<ArrowRecordBatch> batches,
        ArrowRecordBatch firstBatch,
        ParquetSchemaTree schemaTree,
        ParquetWriteOptions options,
        PooledBufferWriter bufferWriter)
    {
        using var headerWriter = new PooledBufferWriter(256);
        using var dictWriter = new PooledBufferWriter(4096);
        using var valWriter = new PooledBufferWriter(4096);
        using var repWriter = new PooledBufferWriter(1024);
        using var defWriter = new PooledBufferWriter(1024);

        var rowGroups = new List<RowGroup>(batches.Count);
        var pendingMetadataExtras = new List<PendingIndexOrBloom>();
        long totalRows = 0;

        for (int rgIdx = 0; rgIdx < batches.Count; rgIdx++)
        {
            var batch = batches[rgIdx] ?? throw new ArgumentException($"Batch at index {rgIdx} is null.", nameof(batches));
            ValidateBatchCompatibility(batch, firstBatch, rgIdx);

            ShreddedLeafStream[]? shreddedLeaves = schemaTree.IsFlat
                ? null
                : DremelCodec.ShredBatch(schemaTree, batch);

            int leafCount = schemaTree.Leaves.Count;
            var columnChunks = new List<ColumnChunk>(leafCount);
            long totalRgUncompressed = 0;
            long totalRgCompressed = 0;
            long rgStartOffset = stream.Position;

            for (int leafIdx = 0; leafIdx < leafCount; leafIdx++)
            {
                var leaf = schemaTree.Leaves[leafIdx];
                ArrowColumn sourceCol;
                uint[]? repLevels;
                uint[]? defLevels;
                int totalLeafEntries;

                if (shreddedLeaves == null)
                {
                    sourceCol = batch.Columns[leafIdx];
                    repLevels = null;
                    defLevels = BuildFlatDefLevels(sourceCol);
                    totalLeafEntries = sourceCol.Length;
                }
                else
                {
                    var ls = shreddedLeaves[leafIdx];
                    sourceCol = ls.SourceLeafColumn ?? ls.NonNullLeafValues;
                    repLevels = ls.RepLevels.ToArray();
                    defLevels = ls.DefLevels.ToArray();
                    totalLeafEntries = ls.RepLevels.Count;
                }

                // Resolve encoding strategy for this column
                ParquetColumnEncodingStrategy strategy = ResolveColumnStrategy(leaf, options);

                // Compute chunk-level Bloom filter & chunk statistics
                ParquetBloomFilter? bloomFilter = null;
                if (options.WriteBloomFilters)
                {
                    int distinctEstimate = Math.Max(batch.RowCount, 16);
                    bloomFilter = new ParquetBloomFilter(ParquetBloomFilter.OptimalNumBytes(distinctEstimate, options.BloomFilterFpp));
                }

                var colIndex = options.WritePageIndex ? new ColumnIndex() : null;
                var offIndex = options.WritePageIndex ? new OffsetIndex() : null;
                var usedEncodings = new HashSet<ParquetEncoding>();
                var encodingCounts = new Dictionary<(PageType, ParquetEncoding), int>();

                long? dictOffset = null;
                long firstDataPageOffset = -1;
                long chunkUncompressedBytes = 0;
                long chunkCompressedBytes = 0;

                // Determine page slicing over totalLeafEntries
                int maxPageValues = options.MaxPageRows > 0 ? options.MaxPageRows : Math.Max(totalLeafEntries, 1);

                // For flat Dictionary encoding, write one DictionaryPage per column chunk when MaxPageRows <= 0 or single chunk
                bool tryDictionary = strategy is ParquetColumnEncodingStrategy.Auto or ParquetColumnEncodingStrategy.Dictionary;
                ParquetEncoding resolvedChunkEncoding = strategy switch
                {
                    ParquetColumnEncodingStrategy.DeltaBinaryPacked => ParquetEncoding.DeltaBinaryPacked,
                    ParquetColumnEncodingStrategy.DeltaByteArray => ParquetEncoding.DeltaByteArray,
                    ParquetColumnEncodingStrategy.DeltaLengthByteArray => ParquetEncoding.DeltaLengthByteArray,
                    ParquetColumnEncodingStrategy.ByteStreamSplit => ParquetEncoding.ByteStreamSplit,
                    _ => ParquetEncoding.Plain
                };

                // If dictionary is requested and single page (or multi-page flat? write DictionaryPage only when single page or use per-chunk dict when shredded == null)
                if (tryDictionary && totalLeafEntries > 0 && shreddedLeaves == null && (options.MaxPageRows <= 0 || options.MaxPageRows >= totalLeafEntries))
                {
                    int nonNullAll = sourceCol.Length - sourceCol.NullCount;
                    dictWriter.Reset();
                    valWriter.Reset();
                    ReadOnlySpan<uint> allDefs = defLevels != null ? defLevels.AsSpan() : ReadOnlySpan<uint>.Empty;
                    int fixedW = GetLeafPhysicalWidth(leaf);

                    if (ParquetDictionaryTable.TryEncode(sourceCol, leaf.PhysicalType, fixedW, allDefs, (uint)leaf.MaxDefLevel, nonNullAll, dictWriter, valWriter, out int dictCount))
                    {
                        byte[]? dictComp = null;
                        try
                        {
                            int dictUncompLen = dictWriter.WrittenCount;
                            int dictCompLen = ParquetCompression.Compress(options.Codec, dictWriter.WrittenSpan, out dictComp, options.ZstdCompressionLevel);

                            dictOffset = stream.Position;
                            var dictHdr = new PageHeader
                            {
                                Type = PageType.DictionaryPage,
                                UncompressedPageSize = dictUncompLen,
                                CompressedPageSize = dictCompLen,
                                DictionaryPageHeader = new DictionaryPageHeader
                                {
                                    NumValues = dictCount,
                                    Encoding = ParquetEncoding.Plain
                                }
                            };
                            headerWriter.Reset();
                            ParquetThriftCodec.WritePageHeader(headerWriter, dictHdr);
                            stream.Write(headerWriter.WrittenSpan);
                            stream.Write(dictComp != null ? dictComp.AsSpan(0, dictCompLen) : dictWriter.WrittenSpan);

                            chunkUncompressedBytes += headerWriter.WrittenCount + dictUncompLen;
                            chunkCompressedBytes += headerWriter.WrittenCount + dictCompLen;
                            usedEncodings.Add(ParquetEncoding.Plain);
                            usedEncodings.Add(ParquetEncoding.RleDictionary);
                            IncrementEncodingStat(encodingCounts, PageType.DictionaryPage, ParquetEncoding.Plain);

                            firstDataPageOffset = stream.Position;

                            // Write single DataPage using pre-encoded valWriter (dictionary indices)
                            WriteSingleDataPage(
                                stream,
                                leaf,
                                sourceCol,
                                defLevels,
                                repLevels,
                                totalLeafEntries,
                                pageTopRows: batch.RowCount,
                                ParquetEncoding.RleDictionary,
                                valWriter.WrittenSpan,
                                options,
                                headerWriter,
                                bufferWriter,
                                repWriter,
                                defWriter,
                                colIndex,
                                offIndex,
                                bloomFilter,
                                firstRowIndexInRg: 0,
                                out ParquetStatistics? pageStats,
                                out long pageUncomp,
                                out long pageComp);

                            chunkUncompressedBytes += pageUncomp;
                            chunkCompressedBytes += pageComp;
                            IncrementEncodingStat(encodingCounts, options.PageVersion == ParquetPageVersion.V2 ? PageType.DataPageV2 : PageType.DataPage, ParquetEncoding.RleDictionary);

                            FinalizeColumnChunk(
                                leaf,
                                options,
                                totalLeafEntries,
                                dictOffset,
                                firstDataPageOffset,
                                chunkUncompressedBytes,
                                chunkCompressedBytes,
                                usedEncodings,
                                encodingCounts,
                                pageStats,
                                colIndex,
                                offIndex,
                                bloomFilter,
                                columnChunks,
                                pendingMetadataExtras);

                            totalRgUncompressed += chunkUncompressedBytes;
                            totalRgCompressed += chunkCompressedBytes;
                            continue;
                        }
                        finally
                        {
                            if (dictComp != null) ArrayPool<byte>.Shared.Return(dictComp);
                        }
                    }
                }

                // Multi-page or non-dictionary path (handles nested Dremel + flat multi-page + all encodings!)
                bool isUnsignedLeaf = leaf.ArrowField.DataType.Id is ArrowTypeId.UInt8 or ArrowTypeId.UInt16 or ArrowTypeId.UInt32 or ArrowTypeId.UInt64;
                var chunkStatsTracker = options.WriteStatistics ? new StatsAccumulator(leaf.PhysicalType, leaf.TypeLength, isUnsignedLeaf) : null;
                long chunkNullCount = 0;

                if (totalLeafEntries == 0)
                {
                    // Empty batch (0 rows) still needs a valid chunk offset
                    firstDataPageOffset = stream.Position;
                }
                else
                {
                    int entryOffset = 0;
                    long rowInRg = 0;

                    while (entryOffset < totalLeafEntries)
                    {
                        int pageEntries = Math.Min(maxPageValues, totalLeafEntries - entryOffset);
                        // For nested columns, expand pageEntries to finish the current top-level row boundary
                        if (repLevels != null && entryOffset + pageEntries < totalLeafEntries)
                        {
                            while (entryOffset + pageEntries < totalLeafEntries && repLevels[entryOffset + pageEntries] != 0u)
                            {
                                pageEntries++;
                            }
                        }

                        int pageTopRows = repLevels == null
                            ? pageEntries
                            : CountZeroReps(repLevels.AsSpan(entryOffset, pageEntries));

                        ReadOnlySpan<uint> pageRep = repLevels != null ? repLevels.AsSpan(entryOffset, pageEntries) : ReadOnlySpan<uint>.Empty;
                        ReadOnlySpan<uint> pageDef = defLevels != null ? defLevels.AsSpan(entryOffset, pageEntries) : ReadOnlySpan<uint>.Empty;

                        ArrowColumn pageValueCol;
                        if (shreddedLeaves == null)
                        {
                            pageValueCol = (entryOffset == 0 && pageEntries == sourceCol.Length)
                                ? sourceCol
                                : sourceCol.Slice(entryOffset, pageEntries);
                        }
                        else
                        {
                            pageValueCol = BuildShreddedPageValues(shreddedLeaves[leafIdx], entryOffset, pageEntries);
                        }

                        // Count nulls & non-nulls in page
                        int pageNonNulls = 0;
                        if (pageDef.IsEmpty)
                        {
                            pageNonNulls = pageEntries;
                        }
                        else
                        {
                            uint maxDef = (uint)leaf.MaxDefLevel;
                            for (int k = 0; k < pageEntries; k++)
                            {
                                if (pageDef[k] == maxDef) pageNonNulls++;
                            }
                        }
                        int pageNulls = pageEntries - pageNonNulls;
                        chunkNullCount += pageNulls;

                        // Encode values into valWriter
                        valWriter.Reset();
                        ParquetEncoding actualEnc = EncodeValuesForPage(
                            leaf,
                            pageValueCol,
                            shreddedLeaves != null ? ReadOnlySpan<uint>.Empty : pageDef,
                            (uint)leaf.MaxDefLevel,
                            pageNonNulls,
                            resolvedChunkEncoding,
                            valWriter);

                        usedEncodings.Add(actualEnc);
                        if (leaf.MaxDefLevel > 0) usedEncodings.Add(ParquetEncoding.Rle);
                        if (leaf.MaxRepLevel > 0) usedEncodings.Add(ParquetEncoding.Rle);

                        if (bloomFilter != null || chunkStatsTracker != null)
                        {
                            AccumulateStatsAndBloom(
                                leaf,
                                pageValueCol,
                                shreddedLeaves != null ? ReadOnlySpan<uint>.Empty : pageDef,
                                (uint)leaf.MaxDefLevel,
                                chunkStatsTracker,
                                bloomFilter,
                                out ParquetStatistics? pageStats);

                            if (pageStats != null) pageStats.NullCount = pageNulls;

                            long pageStartOff = stream.Position;
                            if (firstDataPageOffset < 0) firstDataPageOffset = pageStartOff;

                            WriteSingleDataPage(
                                stream,
                                leaf,
                                pageValueCol,
                                pageDef,
                                pageRep,
                                pageEntries,
                                pageTopRows,
                                actualEnc,
                                valWriter.WrittenSpan,
                                options,
                                headerWriter,
                                bufferWriter,
                                repWriter,
                                defWriter,
                                colIndex,
                                offIndex,
                                bloomFilter: null, // already populated above
                                rowInRg,
                                out _,
                                out long pageUncomp,
                                out long pageComp,
                                precomputedPageStats: pageStats);

                            chunkUncompressedBytes += pageUncomp;
                            chunkCompressedBytes += pageComp;
                        }
                        else
                        {
                            long pageStartOff = stream.Position;
                            if (firstDataPageOffset < 0) firstDataPageOffset = pageStartOff;

                            WriteSingleDataPage(
                                stream,
                                leaf,
                                pageValueCol,
                                pageDef,
                                pageRep,
                                pageEntries,
                                pageTopRows,
                                actualEnc,
                                valWriter.WrittenSpan,
                                options,
                                headerWriter,
                                bufferWriter,
                                repWriter,
                                defWriter,
                                colIndex,
                                offIndex,
                                bloomFilter: null,
                                rowInRg,
                                out _,
                                out long pageUncomp,
                                out long pageComp);

                            chunkUncompressedBytes += pageUncomp;
                            chunkCompressedBytes += pageComp;
                        }

                        IncrementEncodingStat(encodingCounts, options.PageVersion == ParquetPageVersion.V2 ? PageType.DataPageV2 : PageType.DataPage, actualEnc);
                        entryOffset += pageEntries;
                        rowInRg += pageTopRows;
                    }
                }

                ParquetStatistics? finalChunkStats = chunkStatsTracker?.ToStatistics(chunkNullCount);
                FinalizeColumnChunk(
                    leaf,
                    options,
                    totalLeafEntries,
                    dictOffset,
                    firstDataPageOffset,
                    chunkUncompressedBytes,
                    chunkCompressedBytes,
                    usedEncodings,
                    encodingCounts,
                    finalChunkStats,
                    colIndex,
                    offIndex,
                    bloomFilter,
                    columnChunks,
                    pendingMetadataExtras);

                totalRgUncompressed += chunkUncompressedBytes;
                totalRgCompressed += chunkCompressedBytes;
            }

            rowGroups.Add(new RowGroup
            {
                Columns = columnChunks,
                NumRows = batch.RowCount,
                TotalByteSize = totalRgUncompressed,
                TotalCompressedSize = totalRgCompressed,
                FileOffset = rgStartOffset,
                Ordinal = (short)rgIdx
            });
            totalRows += batch.RowCount;
        }

        // Write Bloom Filters before Page Indexes & Footer (per Parquet spec layout recommendation)
        for (int i = 0; i < pendingMetadataExtras.Count; i++)
        {
            var item = pendingMetadataExtras[i];
            if (item.BloomFilter != null && item.Chunk.MetaData != null)
            {
                long bfOffset = stream.Position;
                var bfHdr = new BloomFilterHeader { NumBytes = item.BloomFilter.NumBytes };
                bufferWriter.Reset();
                ParquetThriftCodec.WriteBloomFilterHeader(bufferWriter, bfHdr);
                stream.Write(bufferWriter.WrittenSpan);

                byte[] bitset = ArrayPool<byte>.Shared.Rent(item.BloomFilter.NumBytes);
                try
                {
                    Span<byte> span = bitset.AsSpan(0, item.BloomFilter.NumBytes);
                    item.BloomFilter.WriteBitset(span);
                    stream.Write(span);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bitset);
                }

                item.Chunk.MetaData.BloomFilterOffset = bfOffset;
                item.Chunk.MetaData.BloomFilterLength = checked((int)(stream.Position - bfOffset));
            }
        }

        // Write ColumnIndex & OffsetIndex right before Footer
        for (int i = 0; i < pendingMetadataExtras.Count; i++)
        {
            var item = pendingMetadataExtras[i];
            if (item.ColumnIndex != null && item.ColumnIndex.NullPages.Count > 0)
            {
                long ciOff = stream.Position;
                bufferWriter.Reset();
                ParquetThriftCodec.WriteColumnIndex(bufferWriter, item.ColumnIndex);
                stream.Write(bufferWriter.WrittenSpan);
                item.Chunk.ColumnIndexOffset = ciOff;
                item.Chunk.ColumnIndexLength = bufferWriter.WrittenCount;
            }
            if (item.OffsetIndex != null && item.OffsetIndex.PageLocations.Count > 0)
            {
                long oiOff = stream.Position;
                bufferWriter.Reset();
                ParquetThriftCodec.WriteOffsetIndex(bufferWriter, item.OffsetIndex);
                stream.Write(bufferWriter.WrittenSpan);
                item.Chunk.OffsetIndexOffset = oiOff;
                item.Chunk.OffsetIndexLength = bufferWriter.WrittenCount;
            }
        }

        var fileMetadata = new FileMetaData
        {
            Version = options.PageVersion == ParquetPageVersion.V2 ? 2 : 1,
            Schema = schemaTree.FlatSchemaElements,
            NumRows = totalRows,
            RowGroups = rowGroups,
            CreatedBy = options.CreatedBy
        };

        WriteFooter(stream, fileMetadata, bufferWriter);
    }

    private static void WriteSingleDataPage(
        Stream stream,
        ParquetSchemaNode leaf,
        ArrowColumn pageValueCol,
        ReadOnlySpan<uint> pageDef,
        ReadOnlySpan<uint> pageRep,
        int pageEntries,
        int pageTopRows,
        ParquetEncoding encoding,
        ReadOnlySpan<byte> encodedValues,
        ParquetWriteOptions options,
        PooledBufferWriter headerWriter,
        PooledBufferWriter bufferWriter,
        PooledBufferWriter repWriter,
        PooledBufferWriter defWriter,
        ColumnIndex? colIndex,
        OffsetIndex? offIndex,
        ParquetBloomFilter? bloomFilter,
        long firstRowIndexInRg,
        out ParquetStatistics? pageStatsOut,
        out long pageUncompTotal,
        out long pageCompTotal,
        ParquetStatistics? precomputedPageStats = null)
    {
        pageStatsOut = precomputedPageStats;
        int pageNulls = 0;
        if (!pageDef.IsEmpty)
        {
            uint maxD = (uint)leaf.MaxDefLevel;
            for (int i = 0; i < pageDef.Length; i++)
            {
                if (pageDef[i] < maxD) pageNulls++;
            }
        }
        else
        {
            pageNulls = pageValueCol.NullCount;
        }

        if (pageStatsOut == null && (options.WriteStatistics || options.WritePageIndex || bloomFilter != null))
        {
            bool isUnsignedLeaf = leaf.ArrowField.DataType.Id is ArrowTypeId.UInt8 or ArrowTypeId.UInt16 or ArrowTypeId.UInt32 or ArrowTypeId.UInt64;
            var tracker = new StatsAccumulator(leaf.PhysicalType, leaf.TypeLength, isUnsignedLeaf);
            AccumulateStatsAndBloom(leaf, pageValueCol, pageDef, (uint)leaf.MaxDefLevel, tracker, bloomFilter, out pageStatsOut);
            if (pageStatsOut != null) pageStatsOut.NullCount = pageNulls;
        }

        repWriter.Reset();
        if (leaf.MaxRepLevel > 0 && !pageRep.IsEmpty)
        {
            int repBw = 32 - BitOperations.LeadingZeroCount((uint)leaf.MaxRepLevel);
            int maxRle = ParquetRleCodec.GetMaxEncodedLength(pageRep.Length, repBw);
            Span<byte> dst = repWriter.GetSpan(maxRle);
            int len = ParquetRleCodec.Encode(pageRep, repBw, dst);
            repWriter.Advance(len);
        }

        defWriter.Reset();
        if (leaf.MaxDefLevel > 0 && !pageDef.IsEmpty)
        {
            int defBw = 32 - BitOperations.LeadingZeroCount((uint)leaf.MaxDefLevel);
            int maxRle = ParquetRleCodec.GetMaxEncodedLength(pageDef.Length, defBw);
            Span<byte> dst = defWriter.GetSpan(maxRle);
            int len = ParquetRleCodec.Encode(pageDef, defBw, dst);
            defWriter.Advance(len);
        }

        long pageFileOffset = stream.Position;

        if (options.PageVersion == ParquetPageVersion.V2)
        {
            int repLen = repWriter.WrittenCount;
            int defLen = defWriter.WrittenCount;
            int uncompSize = checked(repLen + defLen + encodedValues.Length);

            byte[]? compVals = null;
            try
            {
                bool compressVals = options.Codec != CompressionCodec.Uncompressed && encodedValues.Length > 0;
                int compValsLen = compressVals
                    ? ParquetCompression.Compress(options.Codec, encodedValues, out compVals, options.ZstdCompressionLevel)
                    : encodedValues.Length;

                int compSize = checked(repLen + defLen + compValsLen);

                var ph = new PageHeader
                {
                    Type = PageType.DataPageV2,
                    UncompressedPageSize = uncompSize,
                    CompressedPageSize = compSize,
                    DataPageHeaderV2 = new DataPageHeaderV2
                    {
                        NumValues = pageEntries,
                        NumNulls = pageNulls,
                        NumRows = pageTopRows,
                        Encoding = encoding,
                        DefinitionLevelsByteLength = defLen,
                        RepetitionLevelsByteLength = repLen,
                        IsCompressed = compressVals,
                        Statistics = options.WriteStatistics ? pageStatsOut : null
                    }
                };

                headerWriter.Reset();
                ParquetThriftCodec.WritePageHeader(headerWriter, ph);
                stream.Write(headerWriter.WrittenSpan);
                if (repLen > 0) stream.Write(repWriter.WrittenSpan);
                if (defLen > 0) stream.Write(defWriter.WrittenSpan);
                if (compVals != null) stream.Write(compVals.AsSpan(0, compValsLen));
                else if (encodedValues.Length > 0) stream.Write(encodedValues);

                pageUncompTotal = headerWriter.WrittenCount + uncompSize;
                pageCompTotal = headerWriter.WrittenCount + compSize;
            }
            finally
            {
                if (compVals != null) ArrayPool<byte>.Shared.Return(compVals);
            }
        }
        else
        {
            bufferWriter.Reset();
            if (leaf.MaxRepLevel > 0)
            {
                Span<byte> len4 = bufferWriter.GetSpan(4);
                BinaryPrimitives.WriteInt32LittleEndian(len4, repWriter.WrittenCount);
                bufferWriter.Advance(4);
                if (repWriter.WrittenCount > 0)
                {
                    Span<byte> d = bufferWriter.GetSpan(repWriter.WrittenCount);
                    repWriter.WrittenSpan.CopyTo(d);
                    bufferWriter.Advance(repWriter.WrittenCount);
                }
            }
            if (leaf.MaxDefLevel > 0)
            {
                Span<byte> len4 = bufferWriter.GetSpan(4);
                BinaryPrimitives.WriteInt32LittleEndian(len4, defWriter.WrittenCount);
                bufferWriter.Advance(4);
                if (defWriter.WrittenCount > 0)
                {
                    Span<byte> d = bufferWriter.GetSpan(defWriter.WrittenCount);
                    defWriter.WrittenSpan.CopyTo(d);
                    bufferWriter.Advance(defWriter.WrittenCount);
                }
            }
            if (encodedValues.Length > 0)
            {
                Span<byte> d = bufferWriter.GetSpan(encodedValues.Length);
                encodedValues.CopyTo(d);
                bufferWriter.Advance(encodedValues.Length);
            }

            int uncompSize = bufferWriter.WrittenCount;
            byte[]? compBuf = null;
            try
            {
                int compSize = ParquetCompression.Compress(options.Codec, bufferWriter.WrittenSpan, out compBuf, options.ZstdCompressionLevel);
                var ph = new PageHeader
                {
                    Type = PageType.DataPage,
                    UncompressedPageSize = uncompSize,
                    CompressedPageSize = compSize,
                    DataPageHeader = new DataPageHeader
                    {
                        NumValues = pageEntries,
                        Encoding = encoding,
                        DefinitionLevelEncoding = ParquetEncoding.Rle,
                        RepetitionLevelEncoding = ParquetEncoding.Rle,
                        Statistics = options.WriteStatistics ? pageStatsOut : null
                    }
                };

                headerWriter.Reset();
                ParquetThriftCodec.WritePageHeader(headerWriter, ph);
                stream.Write(headerWriter.WrittenSpan);
                stream.Write(compBuf != null ? compBuf.AsSpan(0, compSize) : bufferWriter.WrittenSpan);

                pageUncompTotal = headerWriter.WrittenCount + uncompSize;
                pageCompTotal = headerWriter.WrittenCount + compSize;
            }
            finally
            {
                if (compBuf != null) ArrayPool<byte>.Shared.Return(compBuf);
            }
        }

        if (offIndex != null)
        {
            offIndex.PageLocations.Add(new PageLocation
            {
                Offset = pageFileOffset,
                CompressedPageSize = checked((int)pageCompTotal),
                FirstRowIndex = firstRowIndexInRg
            });
        }

        if (colIndex != null)
        {
            bool allNull = pageNonNullCheck(pageEntries, pageNulls);
            colIndex.NullPages.Add(allNull);
            colIndex.MinValues.Add(allNull || pageStatsOut?.MinValue == null ? [] : pageStatsOut.MinValue);
            colIndex.MaxValues.Add(allNull || pageStatsOut?.MaxValue == null ? [] : pageStatsOut.MaxValue);
            colIndex.NullCounts ??= new List<long>();
            colIndex.NullCounts.Add(pageNulls);
        }
    }

    private static bool pageNonNullCheck(int pageEntries, int pageNulls) => pageEntries == 0 || pageNulls >= pageEntries;

    private static void FinalizeColumnChunk(
        ParquetSchemaNode leaf,
        ParquetWriteOptions options,
        long numValues,
        long? dictOffset,
        long firstDataPageOffset,
        long uncompBytes,
        long compBytes,
        HashSet<ParquetEncoding> usedEncodings,
        Dictionary<(PageType, ParquetEncoding), int> encodingCounts,
        ParquetStatistics? chunkStats,
        ColumnIndex? colIndex,
        OffsetIndex? offIndex,
        ParquetBloomFilter? bloomFilter,
        List<ColumnChunk> columnChunks,
        List<PendingIndexOrBloom> pendingExtras)
    {
        var encStats = new List<PageEncodingStats>(encodingCounts.Count);
        foreach (var kv in encodingCounts)
        {
            encStats.Add(new PageEncodingStats { PageType = kv.Key.Item1, Encoding = kv.Key.Item2, Count = kv.Value });
        }

        var chunk = new ColumnChunk
        {
            FileOffset = dictOffset ?? firstDataPageOffset,
            MetaData = new ColumnMetaData
            {
                Type = leaf.PhysicalType,
                Encodings = [.. usedEncodings],
                PathInSchema = leaf.PathInSchema,
                Codec = options.Codec,
                NumValues = numValues,
                TotalUncompressedSize = uncompBytes,
                TotalCompressedSize = compBytes,
                DataPageOffset = firstDataPageOffset,
                DictionaryPageOffset = dictOffset,
                Statistics = options.WriteStatistics ? chunkStats : null,
                EncodingStats = encStats
            }
        };

        columnChunks.Add(chunk);

        if (colIndex != null || offIndex != null || bloomFilter != null)
        {
            pendingExtras.Add(new PendingIndexOrBloom
            {
                Chunk = chunk,
                ColumnIndex = colIndex,
                OffsetIndex = offIndex,
                BloomFilter = bloomFilter
            });
        }
    }

    private static ParquetColumnEncodingStrategy ResolveColumnStrategy(ParquetSchemaNode leaf, ParquetWriteOptions options)
    {
        if (options.ColumnEncodings != null)
        {
            if (options.ColumnEncodings.TryGetValue(leaf.Name, out var s)) return s;
            if (leaf.PathInSchema.Count > 0 && options.ColumnEncodings.TryGetValue(string.Join('.', leaf.PathInSchema), out var s2)) return s2;
        }
        return options.Encoding;
    }

    private static ParquetEncoding EncodeValuesForPage(
        ParquetSchemaNode leaf,
        ArrowColumn col,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        ParquetEncoding desired,
        PooledBufferWriter writer)
    {
        if (nonNullCount == 0) return ParquetEncoding.Plain;

        if (desired == ParquetEncoding.DeltaBinaryPacked &&
            leaf.PhysicalType is ParquetType.Int32 or ParquetType.Int64)
        {
            EncodeDeltaBinaryPacked(col, leaf.PhysicalType, defLevels, maxDefLevel, nonNullCount, writer);
            return ParquetEncoding.DeltaBinaryPacked;
        }

        if (desired == ParquetEncoding.DeltaLengthByteArray && leaf.PhysicalType == ParquetType.ByteArray)
        {
            DeltaByteArrayCodec.EncodeLengthByteArray(col, defLevels, maxDefLevel, nonNullCount, writer);
            return ParquetEncoding.DeltaLengthByteArray;
        }

        if (desired == ParquetEncoding.DeltaByteArray && leaf.PhysicalType == ParquetType.ByteArray)
        {
            DeltaByteArrayCodec.EncodeDeltaByteArray(col, defLevels, maxDefLevel, nonNullCount, writer);
            return ParquetEncoding.DeltaByteArray;
        }

        if (desired == ParquetEncoding.ByteStreamSplit &&
            leaf.PhysicalType is ParquetType.Float or ParquetType.Double or ParquetType.Int32 or ParquetType.Int64 or ParquetType.FixedLenByteArray)
        {
            EncodeByteStreamSplit(col, leaf, defLevels, maxDefLevel, nonNullCount, writer);
            return ParquetEncoding.ByteStreamSplit;
        }

        EncodePlainValues(col, defLevels, maxDefLevel, nonNullCount, writer);
        return ParquetEncoding.Plain;
    }

    private static void EncodeDeltaBinaryPacked(
        ArrowColumn col,
        ParquetType pType,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        PooledBufferWriter writer)
    {
        bool allValid = defLevels.IsEmpty || nonNullCount == col.Length;
        ReadOnlySpan<byte> raw = col.DataBuffer.Span;

        if (pType == ParquetType.Int32)
        {
            if (allValid && col.Field.EffectiveByteWidth == 4)
            {
                DeltaBinaryPackedCodec.EncodeInt32(MemoryMarshal.Cast<byte, int>(raw[..(nonNullCount * 4)]), writer);
                return;
            }
            int[] rented = ArrayPool<int>.Shared.Rent(nonNullCount);
            try
            {
                int w = col.Field.EffectiveByteWidth;
                int idx = 0;
                for (int i = 0; i < col.Length; i++)
                {
                    if (!allValid && defLevels[i] < maxDefLevel) continue;
                    rented[idx++] = w switch
                    {
                        1 => col.Field.DataType.Id == ArrowTypeId.Int8 ? unchecked((sbyte)raw[i]) : raw[i],
                        2 => col.Field.DataType.Id == ArrowTypeId.Int16
                            ? BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(i * 2, 2))
                            : BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(i * 2, 2)),
                        _ => BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(i * 4, 4))
                    };
                }
                DeltaBinaryPackedCodec.EncodeInt32(rented.AsSpan(0, nonNullCount), writer);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(rented);
            }
            return;
        }

        if (allValid)
        {
            DeltaBinaryPackedCodec.EncodeInt64(MemoryMarshal.Cast<byte, long>(raw[..(nonNullCount * 8)]), writer);
            return;
        }
        long[] rented64 = ArrayPool<long>.Shared.Rent(nonNullCount);
        try
        {
            int idx = 0;
            for (int i = 0; i < col.Length; i++)
            {
                if (defLevels[i] < maxDefLevel) continue;
                rented64[idx++] = BinaryPrimitives.ReadInt64LittleEndian(raw.Slice(i * 8, 8));
            }
            DeltaBinaryPackedCodec.EncodeInt64(rented64.AsSpan(0, nonNullCount), writer);
        }
        finally
        {
            ArrayPool<long>.Shared.Return(rented64);
        }
    }

    private static void EncodeByteStreamSplit(
        ArrowColumn col,
        ParquetSchemaNode leaf,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        PooledBufferWriter writer)
    {
        int width = GetLeafPhysicalWidth(leaf);
        int arrowWidth = col.Field.EffectiveByteWidth;
        bool allValid = defLevels.IsEmpty || nonNullCount == col.Length;
        int totalBytes = checked(nonNullCount * width);
        Span<byte> dst = writer.GetSpan(totalBytes);

        if (allValid && width == arrowWidth)
        {
            ByteStreamSplitCodec.Encode(col.DataBuffer.Span[..totalBytes], width, nonNullCount, dst);
            writer.Advance(totalBytes);
            return;
        }

        byte[] tmp = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            ReadOnlySpan<byte> src = col.DataBuffer.Span;
            int outIdx = 0;
            for (int i = 0; i < col.Length; i++)
            {
                if (!allValid && defLevels[i] < maxDefLevel) continue;
                if (width == arrowWidth)
                {
                    src.Slice(i * width, width).CopyTo(tmp.AsSpan(outIdx * width, width));
                }
                else
                {
                    int v = arrowWidth == 1
                        ? (col.Field.DataType.Id == ArrowTypeId.Int8 ? unchecked((sbyte)src[i]) : src[i])
                        : (col.Field.DataType.Id == ArrowTypeId.Int16
                            ? BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2))
                            : BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i * 2, 2)));
                    BinaryPrimitives.WriteInt32LittleEndian(tmp.AsSpan(outIdx * 4, 4), v);
                }
                outIdx++;
            }
            ByteStreamSplitCodec.Encode(tmp.AsSpan(0, totalBytes), width, nonNullCount, dst);
            writer.Advance(totalBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    private static void EncodePlainValues(
        ArrowColumn col,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        int nonNullCount,
        PooledBufferWriter writer)
    {
        int rowCount = col.Length;
        bool allValid = defLevels.IsEmpty || nonNullCount == rowCount;

        switch (col.Field.DataType.Id)
        {
            case ArrowTypeId.Utf8:
            case ArrowTypeId.Binary:
            {
                for (int i = 0; i < rowCount; i++)
                {
                    if (!allValid && defLevels[i] < maxDefLevel) continue;
                    var bytes = col.GetBytes(i);
                    Span<byte> dst = writer.GetSpan(4 + bytes.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(dst[..4], bytes.Length);
                    if (!bytes.IsEmpty) bytes.CopyTo(dst[4..]);
                    writer.Advance(4 + bytes.Length);
                }
                break;
            }

            case ArrowTypeId.Boolean:
            {
                int srcByteLen = (rowCount + 7) >> 3;
                if (col.DataBuffer.Length < srcByteLen)
                {
                    throw new ArgumentException($"Boolean column '{col.Field.Name}' DataBuffer is shorter than {srcByteLen} bytes.");
                }

                ReadOnlySpan<byte> src = col.DataBuffer.Span;
                if (allValid)
                {
                    Span<byte> dst = writer.GetSpan(srcByteLen);
                    src[..srcByteLen].CopyTo(dst);
                    writer.Advance(srcByteLen);
                }
                else
                {
                    int outBytes = (nonNullCount + 7) >> 3;
                    Span<byte> dst = writer.GetSpan(outBytes);
                    dst[..outBytes].Clear();
                    int outBit = 0;
                    for (int i = 0; i < rowCount; i++)
                    {
                        if (defLevels[i] < maxDefLevel) continue;
                        if ((src[i >> 3] & (1 << (i & 7))) != 0) dst[outBit >> 3] |= (byte)(1 << (outBit & 7));
                        outBit++;
                    }
                    writer.Advance(outBytes);
                }
                break;
            }

            case ArrowTypeId.Int8:
            case ArrowTypeId.UInt8:
            case ArrowTypeId.Int16:
            case ArrowTypeId.UInt16:
            {
                int elemW = col.Field.EffectiveByteWidth;
                int needed = checked(rowCount * elemW);
                if (col.DataBuffer.Length < needed)
                {
                    throw new ArgumentException($"Column '{col.Field.Name}' DataBuffer is shorter than {needed} bytes.");
                }
                ReadOnlySpan<byte> src = col.DataBuffer.Span;
                Span<byte> dst = writer.GetSpan(checked(nonNullCount * 4));
                int outIdx = 0;
                for (int i = 0; i < rowCount; i++)
                {
                    if (!allValid && defLevels[i] < maxDefLevel) continue;
                    int val = col.Field.DataType.Id switch
                    {
                        ArrowTypeId.Int8 => unchecked((sbyte)src[i]),
                        ArrowTypeId.UInt8 => src[i],
                        ArrowTypeId.Int16 => BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2)),
                        _ => BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i * 2, 2))
                    };
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(outIdx * 4, 4), val);
                    outIdx++;
                }
                writer.Advance(outIdx * 4);
                break;
            }

            default:
            {
                int elemWidth = col.Field.EffectiveByteWidth;
                if (elemWidth <= 0)
                {
                    ReadOnlySpan<byte> raw = col.DataBuffer.Span;
                    Span<byte> dst = writer.GetSpan(raw.Length);
                    raw.CopyTo(dst);
                    writer.Advance(raw.Length);
                    break;
                }

                int needed = checked(rowCount * elemWidth);
                if (col.DataBuffer.Length < needed)
                {
                    throw new ArgumentException($"Column '{col.Field.Name}' DataBuffer ({col.DataBuffer.Length}) is shorter than {needed} bytes.");
                }

                ReadOnlySpan<byte> src = col.DataBuffer.Span;
                if (allValid)
                {
                    Span<byte> dst = writer.GetSpan(needed);
                    src[..needed].CopyTo(dst);
                    writer.Advance(needed);
                }
                else
                {
                    int outBytes = checked(nonNullCount * elemWidth);
                    Span<byte> dst = writer.GetSpan(outBytes);
                    int outOffset = 0;
                    for (int i = 0; i < rowCount; i++)
                    {
                        if (defLevels[i] < maxDefLevel) continue;
                        src.Slice(i * elemWidth, elemWidth).CopyTo(dst.Slice(outOffset, elemWidth));
                        outOffset += elemWidth;
                    }
                    writer.Advance(outOffset);
                }
                break;
            }
        }
    }

    private static uint[]? BuildFlatDefLevels(ArrowColumn col)
    {
        if (!col.Field.IsNullable) return null;
        uint[] defs = new uint[col.Length];
        if (col.NullCount == 0 || col.NullBitmap.IsEmpty)
        {
            Array.Fill(defs, 1u);
        }
        else
        {
            for (int i = 0; i < col.Length; i++)
            {
                defs[i] = col.IsNull(i) ? 0u : 1u;
            }
        }
        return defs;
    }

    private static ArrowColumn BuildShreddedPageValues(ShreddedLeafStream ls, int entryOffset, int pageEntries)
    {
        // Map leaf entries [entryOffset, entryOffset + pageEntries) that have DefLevel == MaxDefLevel into contiguous non-null values
        var src = ls.SourceLeafColumn;
        var field = ls.Leaf.ArrowField;
        if (src == null) return ls.NonNullLeafValues;

        uint maxDef = (uint)ls.Leaf.MaxDefLevel;
        int valStart = 0;
        for (int i = 0; i < entryOffset; i++)
        {
            if (ls.DefLevels[i] == maxDef) valStart++;
        }
        int valCount = 0;
        for (int i = entryOffset; i < entryOffset + pageEntries; i++)
        {
            if (ls.DefLevels[i] == maxDef) valCount++;
        }
        if (valCount == 0)
        {
            return ls.NonNullLeafValues.Slice(0, 0);
        }
        return ls.NonNullLeafValues.Slice(valStart, valCount);
    }

    private static int CountZeroReps(ReadOnlySpan<uint> reps)
    {
        int count = 0;
        for (int i = 0; i < reps.Length; i++)
        {
            if (reps[i] == 0u) count++;
        }
        return count;
    }

    private static int GetLeafPhysicalWidth(ParquetSchemaNode leaf) => leaf.PhysicalType switch
    {
        ParquetType.Int32 or ParquetType.Float => 4,
        ParquetType.Int64 or ParquetType.Double => 8,
        ParquetType.Int96 => 12,
        ParquetType.FixedLenByteArray => leaf.TypeLength > 0 ? leaf.TypeLength : leaf.ArrowField.EffectiveByteWidth,
        _ => leaf.ArrowField.EffectiveByteWidth
    };

    private static void IncrementEncodingStat(Dictionary<(PageType, ParquetEncoding), int> dict, PageType pt, ParquetEncoding enc)
    {
        var key = (pt, enc);
        dict[key] = dict.TryGetValue(key, out int cur) ? cur + 1 : 1;
    }

    private static void AccumulateStatsAndBloom(
        ParquetSchemaNode leaf,
        ArrowColumn col,
        ReadOnlySpan<uint> defLevels,
        uint maxDefLevel,
        StatsAccumulator? chunkTracker,
        ParquetBloomFilter? bloom,
        out ParquetStatistics? pageStats)
    {
        bool isUnsignedLeaf = leaf.ArrowField.DataType.Id is ArrowTypeId.UInt8 or ArrowTypeId.UInt16 or ArrowTypeId.UInt32 or ArrowTypeId.UInt64;
        var pageTracker = new StatsAccumulator(leaf.PhysicalType, leaf.TypeLength, isUnsignedLeaf);
        bool allValid = defLevels.IsEmpty;
        int pageNulls = 0;

        for (int i = 0; i < col.Length; i++)
        {
            bool isNull = !allValid ? defLevels[i] < maxDefLevel : col.IsNull(i);
            if (isNull)
            {
                pageNulls++;
                continue;
            }

            switch (leaf.PhysicalType)
            {
                case ParquetType.Boolean:
                {
                    bool b = col.GetBoolean(i);
                    pageTracker.AddBoolean(b);
                    chunkTracker?.AddBoolean(b);
                    break;
                }
                case ParquetType.Int32:
                {
                    int v = col.Field.EffectiveByteWidth == 4
                        ? col.GetInt32(i)
                        : ReadNarrowInt(col, i);
                    pageTracker.AddInt32(v);
                    chunkTracker?.AddInt32(v);
                    bloom?.InsertInt32(v);
                    break;
                }
                case ParquetType.Int64:
                {
                    long v = col.GetInt64(i);
                    pageTracker.AddInt64(v);
                    chunkTracker?.AddInt64(v);
                    bloom?.InsertInt64(v);
                    break;
                }
                case ParquetType.Float:
                {
                    float v = col.GetFloat(i);
                    pageTracker.AddFloat(v);
                    chunkTracker?.AddFloat(v);
                    bloom?.InsertFloat(v);
                    break;
                }
                case ParquetType.Double:
                {
                    double v = col.GetDouble(i);
                    pageTracker.AddDouble(v);
                    chunkTracker?.AddDouble(v);
                    bloom?.InsertDouble(v);
                    break;
                }
                case ParquetType.ByteArray:
                {
                    ReadOnlySpan<byte> b = col.GetBytes(i);
                    pageTracker.AddBytes(b);
                    chunkTracker?.AddBytes(b);
                    bloom?.Insert(b);
                    break;
                }
                case ParquetType.FixedLenByteArray:
                {
                    ReadOnlySpan<byte> b = col.GetFixedBytes(i);
                    pageTracker.AddBytes(b);
                    chunkTracker?.AddBytes(b);
                    bloom?.Insert(b);
                    break;
                }
            }
        }

        pageStats = pageTracker.ToStatistics(pageNulls);
    }

    private static int ReadNarrowInt(ArrowColumn col, int row)
    {
        ReadOnlySpan<byte> raw = col.DataBuffer.Span;
        return col.Field.DataType.Id switch
        {
            ArrowTypeId.Int8 => unchecked((sbyte)raw[row]),
            ArrowTypeId.UInt8 => raw[row],
            ArrowTypeId.Int16 => BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(row * 2, 2)),
            ArrowTypeId.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(row * 2, 2)),
            _ => col.GetInt32(row)
        };
    }

    private sealed class StatsAccumulator
    {
        private readonly ParquetType _type;
        private readonly int _fixedLen;
        private readonly bool _isUnsigned;
        private bool _hasValue;
        private int _minI32, _maxI32;
        private long _minI64, _maxI64;
        private float _minF32, _maxF32;
        private double _minF64, _maxF64;
        private bool _minBool, _maxBool;
        private byte[]? _minBytes, _maxBytes;

        public StatsAccumulator(ParquetType type, int fixedLen, bool isUnsigned = false)
        {
            _type = type;
            _fixedLen = fixedLen;
            _isUnsigned = isUnsigned;
        }

        public void AddBoolean(bool v)
        {
            if (!_hasValue) { _minBool = _maxBool = v; _hasValue = true; return; }
            if (!v && _minBool) _minBool = false;
            if (v && !_maxBool) _maxBool = true;
        }

        public void AddInt32(int v)
        {
            if (!_hasValue) { _minI32 = _maxI32 = v; _hasValue = true; return; }
            if (_isUnsigned)
            {
                uint uv = unchecked((uint)v);
                if (uv < unchecked((uint)_minI32)) _minI32 = v;
                if (uv > unchecked((uint)_maxI32)) _maxI32 = v;
            }
            else
            {
                if (v < _minI32) _minI32 = v;
                if (v > _maxI32) _maxI32 = v;
            }
        }

        public void AddInt64(long v)
        {
            if (!_hasValue) { _minI64 = _maxI64 = v; _hasValue = true; return; }
            if (_isUnsigned)
            {
                ulong uv = unchecked((ulong)v);
                if (uv < unchecked((ulong)_minI64)) _minI64 = v;
                if (uv > unchecked((ulong)_maxI64)) _maxI64 = v;
            }
            else
            {
                if (v < _minI64) _minI64 = v;
                if (v > _maxI64) _maxI64 = v;
            }
        }

        public void AddFloat(float v)
        {
            if (float.IsNaN(v)) return;
            if (!_hasValue) { _minF32 = _maxF32 = v; _hasValue = true; return; }
            if (v < _minF32 || (v == 0f && _minF32 == 0f && float.IsNegative(v) && !float.IsNegative(_minF32))) _minF32 = v;
            if (v > _maxF32 || (v == 0f && _maxF32 == 0f && !float.IsNegative(v) && float.IsNegative(_maxF32))) _maxF32 = v;
        }

        public void AddDouble(double v)
        {
            if (double.IsNaN(v)) return;
            if (!_hasValue) { _minF64 = _maxF64 = v; _hasValue = true; return; }
            if (v < _minF64 || (v == 0.0 && _minF64 == 0.0 && double.IsNegative(v) && !double.IsNegative(_minF64))) _minF64 = v;
            if (v > _maxF64 || (v == 0.0 && _maxF64 == 0.0 && !double.IsNegative(v) && double.IsNegative(_maxF64))) _maxF64 = v;
        }

        public void AddBytes(ReadOnlySpan<byte> v)
        {
            if (!_hasValue)
            {
                _minBytes = v.ToArray();
                _maxBytes = (byte[])_minBytes.Clone();
                _hasValue = true;
                return;
            }
            if (v.SequenceCompareTo(_minBytes) < 0) _minBytes = v.ToArray();
            if (v.SequenceCompareTo(_maxBytes) > 0) _maxBytes = v.ToArray();
        }

        public ParquetStatistics ToStatistics(long nullCount)
        {
            var stats = new ParquetStatistics { NullCount = nullCount };
            if (!_hasValue) return stats;

            byte[]? minB = null;
            byte[]? maxB = null;

            switch (_type)
            {
                case ParquetType.Boolean:
                    minB = [(byte)(_minBool ? 1 : 0)];
                    maxB = [(byte)(_maxBool ? 1 : 0)];
                    break;
                case ParquetType.Int32:
                    minB = new byte[4]; maxB = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(minB, _minI32);
                    BinaryPrimitives.WriteInt32LittleEndian(maxB, _maxI32);
                    break;
                case ParquetType.Int64:
                    minB = new byte[8]; maxB = new byte[8];
                    BinaryPrimitives.WriteInt64LittleEndian(minB, _minI64);
                    BinaryPrimitives.WriteInt64LittleEndian(maxB, _maxI64);
                    break;
                case ParquetType.Float:
                    minB = new byte[4]; maxB = new byte[4];
                    BinaryPrimitives.WriteSingleLittleEndian(minB, _minF32);
                    BinaryPrimitives.WriteSingleLittleEndian(maxB, _maxF32);
                    break;
                case ParquetType.Double:
                    minB = new byte[8]; maxB = new byte[8];
                    BinaryPrimitives.WriteDoubleLittleEndian(minB, _minF64);
                    BinaryPrimitives.WriteDoubleLittleEndian(maxB, _maxF64);
                    break;
                case ParquetType.ByteArray:
                case ParquetType.FixedLenByteArray:
                    minB = _minBytes;
                    maxB = _maxBytes;
                    break;
            }

            stats.MinValue = minB;
            stats.MaxValue = maxB;
            stats.Min = minB;
            stats.Max = maxB;
            stats.IsMinValueExact = true;
            stats.IsMaxValueExact = true;
            return stats;
        }
    }
}
