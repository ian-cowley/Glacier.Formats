namespace Glacier.Formats.Parquet;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Glacier.Formats.Arrow;

internal sealed class DecodedLeafStream
{
    public ParquetSchemaNode Leaf { get; }
    public uint[] RepLevels { get; }
    public uint[] DefLevels { get; }
    public int TotalEntries { get; }
    public byte[]? NullBitmap { get; } // valid iff DefLevels[i] == MaxDefLevel
    public byte[]? FixedData { get; }
    public int[]? ByteOffsets { get; }
    public byte[]? ByteData { get; }

    public DecodedLeafStream(
        ParquetSchemaNode leaf,
        uint[] repLevels,
        uint[] defLevels,
        int totalEntries,
        byte[]? fixedData,
        int[]? byteOffsets,
        byte[]? byteData)
    {
        Leaf = leaf;
        RepLevels = repLevels;
        DefLevels = defLevels;
        TotalEntries = totalEntries;
        FixedData = fixedData;
        ByteOffsets = byteOffsets;
        ByteData = byteData;
    }
}

internal sealed class ShreddedLeafStream
{
    public ParquetSchemaNode Leaf { get; }
    public List<uint> RepLevels { get; } = new();
    public List<uint> DefLevels { get; } = new();
    public ArrowColumn NonNullLeafValues { get; set; } = null!;
    public List<int> ValueRowIndices { get; } = new();
    public ArrowColumn? SourceLeafColumn { get; set; }

    public ShreddedLeafStream(ParquetSchemaNode leaf)
    {
        Leaf = leaf;
    }
}

internal static class DremelCodec
{
    public static ShreddedLeafStream[] ShredBatch(ParquetSchemaTree tree, ArrowRecordBatch batch)
    {
        var leafStreams = new ShreddedLeafStream[tree.Leaves.Count];
        for (int i = 0; i < leafStreams.Length; i++)
        {
            leafStreams[i] = new ShreddedLeafStream(tree.Leaves[i]);
        }

        for (int c = 0; c < tree.TopLevelNodes.Count; c++)
        {
            var node = tree.TopLevelNodes[c];
            var col = batch.Columns[c];
            for (int r = 0; r < batch.RowCount; r++)
            {
                ShredEntry(node, col, r, currentRep: 0, parentDef: 0, leafStreams);
            }
        }

        for (int i = 0; i < leafStreams.Length; i++)
        {
            var ls = leafStreams[i];
            ls.NonNullLeafValues = BuildNonNullLeafColumn(ls);
        }

        return leafStreams;
    }

    private static void ShredEntry(
        ParquetSchemaNode node,
        ArrowColumn col,
        int rowIndex,
        int currentRep,
        int parentDef,
        ShreddedLeafStream[] leafStreams)
    {
        bool isNull = col.IsNull(rowIndex);

        if (node.Kind == ParquetNodeKind.Leaf)
        {
            var ls = leafStreams[node.LeafIndex];
            ls.SourceLeafColumn ??= col;
            ls.RepLevels.Add((uint)currentRep);
            if (isNull)
            {
                ls.DefLevels.Add((uint)parentDef);
            }
            else
            {
                ls.DefLevels.Add((uint)node.MaxDefLevel);
                ls.ValueRowIndices.Add(rowIndex);
            }
            return;
        }

        if (isNull)
        {
            EmitNullToSubtreeLeaves(node, currentRep, parentDef, leafStreams);
            return;
        }

        if (node.Kind == ParquetNodeKind.Struct)
        {
            for (int c = 0; c < node.Children.Count; c++)
            {
                ShredEntry(node.Children[c], col.Children[c], rowIndex, currentRep, node.PresentDefLevel, leafStreams);
            }
            return;
        }

        // List or Map
        var (start, count) = col.GetListRange(rowIndex);
        if (count == 0)
        {
            EmitNullToSubtreeLeaves(node, currentRep, node.PresentDefLevel, leafStreams);
            return;
        }

        ArrowColumn childCol = col.Children[0];
        ParquetSchemaNode childNode = node.Children[0];
        for (int e = 0; e < count; e++)
        {
            int elemRep = e == 0 ? currentRep : node.RepeatedRepLevel;
            ShredEntry(childNode, childCol, start + e, elemRep, node.RepeatedDefLevel, leafStreams);
        }
    }

    private static void EmitNullToSubtreeLeaves(
        ParquetSchemaNode node,
        int repLevel,
        int defLevel,
        ShreddedLeafStream[] leafStreams)
    {
        for (int i = 0; i < node.LeafCount; i++)
        {
            var ls = leafStreams[node.FirstLeafIndex + i];
            ls.RepLevels.Add((uint)repLevel);
            ls.DefLevels.Add((uint)defLevel);
        }
    }

    private static ArrowColumn BuildNonNullLeafColumn(ShreddedLeafStream ls)
    {
        var field = new ArrowField(ls.Leaf.Name, ls.Leaf.ArrowField.DataType, isNullable: false,
            null, ls.Leaf.ArrowField.FixedByteWidth, ls.Leaf.ArrowField.DecimalPrecision, ls.Leaf.ArrowField.DecimalScale);
        int count = ls.ValueRowIndices.Count;
        if (count == 0 || ls.SourceLeafColumn == null)
        {
            if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
            {
                return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty);
            }
            return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
        }

        ArrowColumn src = ls.SourceLeafColumn;
        if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
        {
            int[] offsets = GC.AllocateUninitializedArray<int>(count + 1);
            using var writer = new PooledBufferWriter(count * 8);
            for (int i = 0; i < count; i++)
            {
                offsets[i] = writer.WrittenCount;
                var bytes = src.GetBytes(ls.ValueRowIndices[i]);
                if (!bytes.IsEmpty)
                {
                    Span<byte> dst = writer.GetSpan(bytes.Length);
                    bytes.CopyTo(dst);
                    writer.Advance(bytes.Length);
                }
            }
            offsets[count] = writer.WrittenCount;
            byte[] offBytes = MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray();
            byte[] dataBytes = writer.WrittenCount == 0 ? [] : writer.WrittenSpan.ToArray();
            return new ArrowColumn(field, count, 0, ReadOnlyMemory<byte>.Empty, offBytes, dataBytes);
        }

        if (field.DataType.Id == ArrowTypeId.Boolean)
        {
            byte[] bools = new byte[(count + 7) >> 3];
            for (int i = 0; i < count; i++)
            {
                if (src.GetBoolean(ls.ValueRowIndices[i]))
                {
                    bools[i >> 3] |= (byte)(1 << (i & 7));
                }
            }
            return new ArrowColumn(field, count, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, bools);
        }

        int width = field.EffectiveByteWidth;
        if (width <= 0) width = 4;
        byte[] data = new byte[checked(count * width)];
        ReadOnlySpan<byte> srcSpan = src.DataBuffer.Span;
        for (int i = 0; i < count; i++)
        {
            srcSpan.Slice(ls.ValueRowIndices[i] * width, width).CopyTo(data.AsSpan(i * width, width));
        }
        return new ArrowColumn(field, count, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, data);
    }

    public static ArrowColumn MaterializeNode(
        ParquetSchemaNode node,
        IReadOnlyList<DecodedLeafStream> leafStreams,
        int expectedRowCount)
    {
        int startEntry = 0;
        var leadLeaf = leafStreams[node.FirstLeafIndex];
        return MaterializeRange(node, leafStreams, minRepLevel: 0, entryStart: startEntry, entryEnd: leadLeaf.TotalEntries, expectedCount: expectedRowCount, minDefLevel: 0);
    }

    private static ArrowColumn MaterializeRange(
        ParquetSchemaNode node,
        IReadOnlyList<DecodedLeafStream> leafStreams,
        int minRepLevel,
        int entryStart,
        int entryEnd,
        int expectedCount,
        int minDefLevel)
    {
        if (node.Kind == ParquetNodeKind.Leaf)
        {
            return MaterializeLeaf(leafStreams[node.LeafIndex], minRepLevel, entryStart, entryEnd, minDefLevel);
        }

        if (node.Kind == ParquetNodeKind.Struct)
        {
            var lead = leafStreams[node.FirstLeafIndex];
            var boundaries = CollectBoundaryIndices(lead.RepLevels, lead.DefLevels, entryStart, entryEnd, minRepLevel, minDefLevel);
            int rowCount = boundaries.Count;
            byte[] nullBitmap = new byte[(rowCount + 7) >> 3];
            int nullCount = 0;

            for (int r = 0; r < rowCount; r++)
            {
                int entryIdx = boundaries[r];
                if (lead.DefLevels[entryIdx] >= (uint)node.PresentDefLevel)
                {
                    nullBitmap[r >> 3] |= (byte)(1 << (r & 7));
                }
                else
                {
                    nullCount++;
                }
            }

            int startOrd = CountBoundariesBefore(lead.RepLevels, lead.DefLevels, entryStart, minRepLevel, minDefLevel);
            var childCols = new ArrowColumn[node.Children.Count];
            for (int c = 0; c < node.Children.Count; c++)
            {
                var childNode = node.Children[c];
                var (cStart, cEnd) = ResolveChildSpanByOrdinal(leafStreams[childNode.FirstLeafIndex], minRepLevel, minDefLevel, startOrd, rowCount);
                childCols[c] = MaterializeRange(childNode, leafStreams, minRepLevel, cStart, cEnd, rowCount, minDefLevel);
            }

            return new ArrowColumn(
                node.ArrowField,
                rowCount,
                nullCount,
                nullCount > 0 ? nullBitmap : ReadOnlyMemory<byte>.Empty,
                ReadOnlyMemory<byte>.Empty,
                ReadOnlyMemory<byte>.Empty,
                childCols);
        }

        // List or Map
        var leadStream = leafStreams[node.FirstLeafIndex];
        var itemStarts = CollectBoundaryIndices(leadStream.RepLevels, leadStream.DefLevels, entryStart, entryEnd, minRepLevel, minDefLevel);
        int listCount = itemStarts.Count;

        int[] offsets = GC.AllocateUninitializedArray<int>(listCount + 1);
        byte[] listNullBitmap = new byte[(listCount + 7) >> 3];
        int listNullCount = 0;

        var elementRanges = new List<(int Start, int End)>();
        int currentElemOffset = 0;

        for (int r = 0; r < listCount; r++)
        {
            offsets[r] = currentElemOffset;
            int s = itemStarts[r];
            int e = (r + 1 < listCount) ? itemStarts[r + 1] : entryEnd;

            uint firstDef = leadStream.DefLevels[s];
            if (firstDef < (uint)node.PresentDefLevel)
            {
                listNullCount++;
                continue;
            }

            listNullBitmap[r >> 3] |= (byte)(1 << (r & 7));
            if (firstDef < (uint)node.RepeatedDefLevel)
            {
                // Non-null empty list
                continue;
            }

            // Collect individual element sub-ranges inside [s, e) where repLevel <= RepeatedRepLevel,
            // stopping early if we hit a skipped ancestor sentinel (repLevel <= minRepLevel).
            int subStart = s;
            int itemEnd = e;
            for (int k = s + 1; k < e; k++)
            {
                uint rep = leadStream.RepLevels[k];
                if (rep <= (uint)minRepLevel)
                {
                    itemEnd = k;
                    break;
                }
                if (rep <= (uint)node.RepeatedRepLevel)
                {
                    elementRanges.Add((subStart, k));
                    currentElemOffset++;
                    subStart = k;
                }
            }
            elementRanges.Add((subStart, itemEnd));
            currentElemOffset++;
        }
        offsets[listCount] = currentElemOffset;

        // Pass node.RepeatedDefLevel as minDefLevel so any intervening null/empty list sentinels
        // (whose defLevel < node.RepeatedDefLevel) are excluded when materializing the child column.
        ArrowColumn childColumn = elementRanges.Count == 0
            ? BuildEmptyColumn(node.Children[0].ArrowField)
            : MaterializeRange(
                node.Children[0],
                leafStreams,
                node.RepeatedRepLevel,
                elementRanges[0].Start,
                elementRanges[^1].End,
                elementRanges.Count,
                node.RepeatedDefLevel);

        return new ArrowColumn(
            node.ArrowField,
            listCount,
            listNullCount,
            listNullCount > 0 ? listNullBitmap : ReadOnlyMemory<byte>.Empty,
            MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(),
            ReadOnlyMemory<byte>.Empty,
            [childColumn]);
    }

    private static ArrowColumn BuildEmptyColumn(ArrowField field)
    {
        if (field.DataType.Id == ArrowTypeId.Struct)
        {
            var children = new ArrowColumn[field.Children.Count];
            for (int i = 0; i < children.Length; i++) children[i] = BuildEmptyColumn(field.Children[i]);
            return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, children);
        }
        if (field.DataType.Id is ArrowTypeId.List or ArrowTypeId.Map)
        {
            var child = field.Children.Count > 0 ? BuildEmptyColumn(field.Children[0]) : BuildEmptyColumn(new ArrowField("item", ArrowType.Int32));
            return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty, [child]);
        }
        if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
        {
            return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, new byte[4], ReadOnlyMemory<byte>.Empty);
        }
        return new ArrowColumn(field, 0, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
    }

    private static int CountBoundariesBefore(uint[] repLevels, uint[] defLevels, int entryIndex, int maxBoundaryRep, int minDefLevel)
    {
        int count = 0;
        for (int i = 0; i < entryIndex; i++)
        {
            if (repLevels[i] <= (uint)maxBoundaryRep && defLevels[i] >= (uint)minDefLevel) count++;
        }
        return count;
    }

    private static (int Start, int End) ResolveChildSpanByOrdinal(DecodedLeafStream childLead, int maxBoundaryRep, int minDefLevel, int startOrd, int ordCount)
    {
        if (ordCount == 0) return (0, 0);
        int seen = 0;
        int start = -1;
        int endOrd = startOrd + ordCount;
        for (int i = 0; i < childLead.TotalEntries; i++)
        {
            if (childLead.RepLevels[i] <= (uint)maxBoundaryRep && childLead.DefLevels[i] >= (uint)minDefLevel)
            {
                if (seen == startOrd) start = i;
                if (seen == endOrd) return (start, i);
                seen++;
            }
        }
        return (start < 0 ? 0 : start, childLead.TotalEntries);
    }

    private static List<int> CollectBoundaryIndices(uint[] repLevels, uint[] defLevels, int entryStart, int entryEnd, int maxBoundaryRep, int minDefLevel)
    {
        var list = new List<int>();
        for (int i = entryStart; i < entryEnd; i++)
        {
            if (repLevels[i] <= (uint)maxBoundaryRep && defLevels[i] >= (uint)minDefLevel)
            {
                list.Add(i);
            }
        }
        return list;
    }

    private static ArrowColumn MaterializeLeaf(
        DecodedLeafStream stream,
        int minRepLevel,
        int entryStart,
        int entryEnd,
        int minDefLevel)
    {
        int count = 0;
        for (int i = entryStart; i < entryEnd; i++)
        {
            if (stream.RepLevels[i] <= (uint)minRepLevel && stream.DefLevels[i] >= (uint)minDefLevel) count++;
        }

        if (count == 0)
        {
            return BuildEmptyColumn(stream.Leaf.ArrowField);
        }

        byte[] nullBitmap = new byte[(count + 7) >> 3];
        int nullCount = 0;
        uint maxDef = (uint)stream.Leaf.MaxDefLevel;
        var field = stream.Leaf.ArrowField;

        if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
        {
            int[] offsets = GC.AllocateUninitializedArray<int>(count + 1);
            using var writer = new PooledBufferWriter(Math.Max(count * 8, 64));
            int outIdx = 0;
            for (int i = entryStart; i < entryEnd; i++)
            {
                if (stream.RepLevels[i] > (uint)minRepLevel || stream.DefLevels[i] < (uint)minDefLevel) continue;
                offsets[outIdx] = writer.WrittenCount;
                if (stream.DefLevels[i] == maxDef)
                {
                    nullBitmap[outIdx >> 3] |= (byte)(1 << (outIdx & 7));
                    int s = stream.ByteOffsets![i];
                    int len = stream.ByteOffsets[i + 1] - s;
                    if (len > 0)
                    {
                        Span<byte> dst = writer.GetSpan(len);
                        stream.ByteData.AsSpan(s, len).CopyTo(dst);
                        writer.Advance(len);
                    }
                }
                else
                {
                    nullCount++;
                }
                outIdx++;
            }
            offsets[count] = writer.WrittenCount;
            return new ArrowColumn(
                field,
                count,
                nullCount,
                nullCount > 0 ? nullBitmap : ReadOnlyMemory<byte>.Empty,
                MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(),
                writer.WrittenCount == 0 ? [] : writer.WrittenSpan.ToArray());
        }

        if (field.DataType.Id == ArrowTypeId.Boolean)
        {
            byte[] bools = new byte[(count + 7) >> 3];
            int outIdx = 0;
            for (int i = entryStart; i < entryEnd; i++)
            {
                if (stream.RepLevels[i] > (uint)minRepLevel || stream.DefLevels[i] < (uint)minDefLevel) continue;
                if (stream.DefLevels[i] == maxDef)
                {
                    nullBitmap[outIdx >> 3] |= (byte)(1 << (outIdx & 7));
                    if ((stream.FixedData![i >> 3] & (1 << (i & 7))) != 0)
                    {
                        bools[outIdx >> 3] |= (byte)(1 << (outIdx & 7));
                    }
                }
                else
                {
                    nullCount++;
                }
                outIdx++;
            }
            return new ArrowColumn(field, count, nullCount, nullCount > 0 ? nullBitmap : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, bools);
        }

        int width = field.EffectiveByteWidth;
        if (width <= 0) width = 4;
        byte[] dstFixed = new byte[checked(count * width)];
        int dstIdx = 0;
        for (int i = entryStart; i < entryEnd; i++)
        {
            if (stream.RepLevels[i] > (uint)minRepLevel || stream.DefLevels[i] < (uint)minDefLevel) continue;
            if (stream.DefLevels[i] == maxDef)
            {
                nullBitmap[dstIdx >> 3] |= (byte)(1 << (dstIdx & 7));
                stream.FixedData.AsSpan(i * width, width).CopyTo(dstFixed.AsSpan(dstIdx * width, width));
            }
            else
            {
                nullCount++;
            }
            dstIdx++;
        }

        return new ArrowColumn(field, count, nullCount, nullCount > 0 ? nullBitmap : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, dstFixed);
    }
}
