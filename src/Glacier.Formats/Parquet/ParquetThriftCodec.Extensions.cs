namespace Glacier.Formats.Parquet;

using System;
using System.Buffers;
using System.Collections.Generic;

public static partial class ParquetThriftCodec
{
    /// <summary>Writes a Parquet <see cref="ColumnIndex"/> to an <see cref="IBufferWriter{Byte}"/>.</summary>
    internal static void WriteColumnIndex(IBufferWriter<byte> bufferWriter, ColumnIndex index)
    {
        var writer = new ThriftBufferWriter(bufferWriter);
        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.List);
        writer.WriteListBegin(ThriftType.BooleanTrue, index.NullPages.Count);
        foreach (bool np in index.NullPages) writer.WriteListBoolElement(np);

        writer.WriteFieldBegin(2, ThriftType.List);
        writer.WriteListBegin(ThriftType.Binary, index.MinValues.Count);
        foreach (byte[] min in index.MinValues) writer.WriteBinary(min);

        writer.WriteFieldBegin(3, ThriftType.List);
        writer.WriteListBegin(ThriftType.Binary, index.MaxValues.Count);
        foreach (byte[] max in index.MaxValues) writer.WriteBinary(max);

        writer.WriteFieldBegin(4, ThriftType.I32);
        writer.WriteI32((int)index.BoundaryOrder);

        if (index.NullCounts != null)
        {
            writer.WriteFieldBegin(5, ThriftType.List);
            writer.WriteListBegin(ThriftType.I64, index.NullCounts.Count);
            foreach (long nc in index.NullCounts) writer.WriteI64(nc);
        }

        writer.WriteStructEnd();
    }

    /// <summary>Reads a Parquet <see cref="ColumnIndex"/> from a byte span.</summary>
    public static ColumnIndex ReadColumnIndex(ReadOnlySpan<byte> data)
    {
        var reader = new ThriftSpanReader(data);
        var index = new ColumnIndex();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    reader.ReadListBegin(out _, out int npCount);
                    index.NullPages = new List<bool>(npCount);
                    for (int i = 0; i < npCount; i++) index.NullPages.Add(reader.ReadListBoolElement());
                    break;
                case 2:
                    reader.ReadListBegin(out _, out int minCount);
                    index.MinValues = new List<byte[]>(minCount);
                    for (int i = 0; i < minCount; i++) index.MinValues.Add(reader.ReadBinary());
                    break;
                case 3:
                    reader.ReadListBegin(out _, out int maxCount);
                    index.MaxValues = new List<byte[]>(maxCount);
                    for (int i = 0; i < maxCount; i++) index.MaxValues.Add(reader.ReadBinary());
                    break;
                case 4:
                    index.BoundaryOrder = (BoundaryOrder)reader.ReadI32();
                    break;
                case 5:
                    reader.ReadListBegin(out _, out int ncCount);
                    index.NullCounts = new List<long>(ncCount);
                    for (int i = 0; i < ncCount; i++) index.NullCounts.Add(reader.ReadI64());
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }
        return index;
    }

    /// <summary>Writes a Parquet <see cref="OffsetIndex"/> to an <see cref="IBufferWriter{Byte}"/>.</summary>
    internal static void WriteOffsetIndex(IBufferWriter<byte> bufferWriter, OffsetIndex index)
    {
        var writer = new ThriftBufferWriter(bufferWriter);
        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.List);
        writer.WriteListBegin(ThriftType.Struct, index.PageLocations.Count);
        foreach (var loc in index.PageLocations)
        {
            writer.WriteStructBegin();
            writer.WriteFieldBegin(1, ThriftType.I64);
            writer.WriteI64(loc.Offset);
            writer.WriteFieldBegin(2, ThriftType.I32);
            writer.WriteI32(loc.CompressedPageSize);
            writer.WriteFieldBegin(3, ThriftType.I64);
            writer.WriteI64(loc.FirstRowIndex);
            writer.WriteStructEnd();
        }

        writer.WriteStructEnd();
    }

    /// <summary>Reads a Parquet <see cref="OffsetIndex"/> from a byte span.</summary>
    public static OffsetIndex ReadOffsetIndex(ReadOnlySpan<byte> data)
    {
        var reader = new ThriftSpanReader(data);
        var index = new OffsetIndex();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    reader.ReadListBegin(out _, out int count);
                    index.PageLocations = new List<PageLocation>(count);
                    for (int i = 0; i < count; i++)
                    {
                        var loc = new PageLocation();
                        reader.ReadStructBegin();
                        while (reader.ReadFieldBegin(out short lf, out var lt))
                        {
                            switch (lf)
                            {
                                case 1: loc.Offset = reader.ReadI64(); break;
                                case 2: loc.CompressedPageSize = reader.ReadI32(); break;
                                case 3: loc.FirstRowIndex = reader.ReadI64(); break;
                                default: reader.Skip(lt); break;
                            }
                        }
                        index.PageLocations.Add(loc);
                    }
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }
        return index;
    }

    /// <summary>Writes a <see cref="BloomFilterHeader"/> to an <see cref="IBufferWriter{Byte}"/>.</summary>
    internal static void WriteBloomFilterHeader(IBufferWriter<byte> bufferWriter, BloomFilterHeader header)
    {
        var writer = new ThriftBufferWriter(bufferWriter);
        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(header.NumBytes);

        writer.WriteFieldBegin(2, ThriftType.Struct);
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.Struct); // SPLIT_BLOCK
        writer.WriteStructBegin();
        writer.WriteStructEnd();
        writer.WriteStructEnd();

        writer.WriteFieldBegin(3, ThriftType.Struct);
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.Struct); // XXHASH
        writer.WriteStructBegin();
        writer.WriteStructEnd();
        writer.WriteStructEnd();

        writer.WriteFieldBegin(4, ThriftType.Struct);
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.Struct); // UNCOMPRESSED
        writer.WriteStructBegin();
        writer.WriteStructEnd();
        writer.WriteStructEnd();

        writer.WriteStructEnd();
    }

    /// <summary>Reads a <see cref="BloomFilterHeader"/> from a <see cref="ThriftCompactReader"/>.</summary>
    public static BloomFilterHeader ReadBloomFilterHeader(ThriftCompactReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var header = new BloomFilterHeader();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    header.NumBytes = reader.ReadI32();
                    break;
                case 2:
                    header.Algorithm = (BloomFilterAlgorithm)ReadUnionBranchZeroBased(reader);
                    break;
                case 3:
                    header.Hash = (BloomFilterHash)ReadUnionBranchZeroBased(reader);
                    break;
                case 4:
                    header.Compression = (BloomFilterCompression)ReadUnionBranchZeroBased(reader);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }
        return header;
    }

    private static int ReadUnionBranchZeroBased(ThriftCompactReader reader)
    {
        int branch = 0;
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fId, out var fType))
        {
            branch = fId - 1;
            reader.Skip(fType);
        }
        return branch;
    }

    private static void WriteSchemaElement(ThriftCompactWriter writer, SchemaElement elem)
    {
        writer.WriteStructBegin();
        if (elem.Type.HasValue)
        {
            writer.WriteFieldBegin(1, ThriftType.I32);
            writer.WriteI32((int)elem.Type.Value);
        }
        if (elem.TypeLength.HasValue)
        {
            writer.WriteFieldBegin(2, ThriftType.I32);
            writer.WriteI32(elem.TypeLength.Value);
        }
        if (elem.RepetitionType.HasValue)
        {
            writer.WriteFieldBegin(3, ThriftType.I32);
            writer.WriteI32((int)elem.RepetitionType.Value);
        }
        writer.WriteFieldBegin(4, ThriftType.Binary);
        writer.WriteString(elem.Name);
        if (elem.NumChildren.HasValue)
        {
            writer.WriteFieldBegin(5, ThriftType.I32);
            writer.WriteI32(elem.NumChildren.Value);
        }
        if (elem.ConvertedType.HasValue)
        {
            writer.WriteFieldBegin(6, ThriftType.I32);
            writer.WriteI32(elem.ConvertedType.Value);
        }
        if (elem.Scale.HasValue)
        {
            writer.WriteFieldBegin(7, ThriftType.I32);
            writer.WriteI32(elem.Scale.Value);
        }
        if (elem.Precision.HasValue)
        {
            writer.WriteFieldBegin(8, ThriftType.I32);
            writer.WriteI32(elem.Precision.Value);
        }
        if (elem.FieldId.HasValue)
        {
            writer.WriteFieldBegin(9, ThriftType.I32);
            writer.WriteI32(elem.FieldId.Value);
        }
        if (elem.LogicalType != null)
        {
            writer.WriteFieldBegin(10, ThriftType.Struct);
            WriteLogicalType(writer, elem.LogicalType);
        }
        writer.WriteStructEnd();
    }

    private static void WriteSchemaElement(ref ThriftBufferWriter writer, SchemaElement elem)
    {
        writer.WriteStructBegin();
        if (elem.Type.HasValue)
        {
            writer.WriteFieldBegin(1, ThriftType.I32);
            writer.WriteI32((int)elem.Type.Value);
        }
        if (elem.TypeLength.HasValue)
        {
            writer.WriteFieldBegin(2, ThriftType.I32);
            writer.WriteI32(elem.TypeLength.Value);
        }
        if (elem.RepetitionType.HasValue)
        {
            writer.WriteFieldBegin(3, ThriftType.I32);
            writer.WriteI32((int)elem.RepetitionType.Value);
        }
        writer.WriteFieldBegin(4, ThriftType.Binary);
        writer.WriteString(elem.Name);
        if (elem.NumChildren.HasValue)
        {
            writer.WriteFieldBegin(5, ThriftType.I32);
            writer.WriteI32(elem.NumChildren.Value);
        }
        if (elem.ConvertedType.HasValue)
        {
            writer.WriteFieldBegin(6, ThriftType.I32);
            writer.WriteI32(elem.ConvertedType.Value);
        }
        if (elem.Scale.HasValue)
        {
            writer.WriteFieldBegin(7, ThriftType.I32);
            writer.WriteI32(elem.Scale.Value);
        }
        if (elem.Precision.HasValue)
        {
            writer.WriteFieldBegin(8, ThriftType.I32);
            writer.WriteI32(elem.Precision.Value);
        }
        if (elem.FieldId.HasValue)
        {
            writer.WriteFieldBegin(9, ThriftType.I32);
            writer.WriteI32(elem.FieldId.Value);
        }
        if (elem.LogicalType != null)
        {
            writer.WriteFieldBegin(10, ThriftType.Struct);
            WriteLogicalType(ref writer, elem.LogicalType);
        }
        writer.WriteStructEnd();
    }

    private static short GetLogicalTypeFieldId(ParquetLogicalTypeKind kind) => kind switch
    {
        ParquetLogicalTypeKind.String => 1,
        ParquetLogicalTypeKind.Map => 2,
        ParquetLogicalTypeKind.List => 3,
        ParquetLogicalTypeKind.Enum => 4,
        ParquetLogicalTypeKind.Decimal => 5,
        ParquetLogicalTypeKind.Date => 6,
        ParquetLogicalTypeKind.Time => 7,
        ParquetLogicalTypeKind.Timestamp => 8,
        ParquetLogicalTypeKind.Integer => 10,
        ParquetLogicalTypeKind.Unknown => 11,
        ParquetLogicalTypeKind.Json => 12,
        ParquetLogicalTypeKind.Bson => 13,
        ParquetLogicalTypeKind.Uuid => 14,
        ParquetLogicalTypeKind.Float16 => 15,
        _ => 11
    };

    private static void WriteLogicalType(ThriftCompactWriter writer, ParquetLogicalType lt)
    {
        writer.WriteStructBegin();
        short fId = GetLogicalTypeFieldId(lt.Kind);
        writer.WriteFieldBegin(fId, ThriftType.Struct);
        writer.WriteStructBegin();
        switch (lt.Kind)
        {
            case ParquetLogicalTypeKind.Decimal:
                writer.WriteFieldBegin(1, ThriftType.I32);
                writer.WriteI32(lt.Scale);
                writer.WriteFieldBegin(2, ThriftType.I32);
                writer.WriteI32(lt.Precision);
                break;
            case ParquetLogicalTypeKind.Time:
            case ParquetLogicalTypeKind.Timestamp:
                writer.WriteBool(1, lt.IsAdjustedToUtc);
                writer.WriteFieldBegin(2, ThriftType.Struct);
                writer.WriteStructBegin();
                writer.WriteFieldBegin((short)((int)lt.TimeUnit + 1), ThriftType.Struct);
                writer.WriteStructBegin();
                writer.WriteStructEnd();
                writer.WriteStructEnd();
                break;
            case ParquetLogicalTypeKind.Integer:
                writer.WriteFieldBegin(1, ThriftType.Byte);
                writer.WriteByte((byte)lt.BitWidth);
                writer.WriteBool(2, lt.IsSigned);
                break;
        }
        writer.WriteStructEnd();
        writer.WriteStructEnd();
    }

    private static void WriteLogicalType(ref ThriftBufferWriter writer, ParquetLogicalType lt)
    {
        writer.WriteStructBegin();
        short fId = GetLogicalTypeFieldId(lt.Kind);
        writer.WriteFieldBegin(fId, ThriftType.Struct);
        writer.WriteStructBegin();
        switch (lt.Kind)
        {
            case ParquetLogicalTypeKind.Decimal:
                writer.WriteFieldBegin(1, ThriftType.I32);
                writer.WriteI32(lt.Scale);
                writer.WriteFieldBegin(2, ThriftType.I32);
                writer.WriteI32(lt.Precision);
                break;
            case ParquetLogicalTypeKind.Time:
            case ParquetLogicalTypeKind.Timestamp:
                writer.WriteBool(1, lt.IsAdjustedToUtc);
                writer.WriteFieldBegin(2, ThriftType.Struct);
                writer.WriteStructBegin();
                writer.WriteFieldBegin((short)((int)lt.TimeUnit + 1), ThriftType.Struct);
                writer.WriteStructBegin();
                writer.WriteStructEnd();
                writer.WriteStructEnd();
                break;
            case ParquetLogicalTypeKind.Integer:
                writer.WriteFieldBegin(1, ThriftType.Byte);
                writer.WriteByte((byte)lt.BitWidth);
                writer.WriteBool(2, lt.IsSigned);
                break;
        }
        writer.WriteStructEnd();
        writer.WriteStructEnd();
    }

    private static void WriteStatistics(ThriftCompactWriter writer, ParquetStatistics stats)
    {
        writer.WriteStructBegin();
        if (stats.Max != null) { writer.WriteFieldBegin(1, ThriftType.Binary); writer.WriteBinary(stats.Max); }
        if (stats.Min != null) { writer.WriteFieldBegin(2, ThriftType.Binary); writer.WriteBinary(stats.Min); }
        if (stats.NullCount.HasValue) { writer.WriteFieldBegin(3, ThriftType.I64); writer.WriteI64(stats.NullCount.Value); }
        if (stats.DistinctCount.HasValue) { writer.WriteFieldBegin(4, ThriftType.I64); writer.WriteI64(stats.DistinctCount.Value); }
        if (stats.MaxValue != null) { writer.WriteFieldBegin(5, ThriftType.Binary); writer.WriteBinary(stats.MaxValue); }
        if (stats.MinValue != null) { writer.WriteFieldBegin(6, ThriftType.Binary); writer.WriteBinary(stats.MinValue); }
        if (stats.IsMaxValueExact.HasValue) writer.WriteBool(7, stats.IsMaxValueExact.Value);
        if (stats.IsMinValueExact.HasValue) writer.WriteBool(8, stats.IsMinValueExact.Value);
        writer.WriteStructEnd();
    }

    private static void WriteStatistics(ref ThriftBufferWriter writer, ParquetStatistics stats)
    {
        writer.WriteStructBegin();
        if (stats.Max != null) { writer.WriteFieldBegin(1, ThriftType.Binary); writer.WriteBinary(stats.Max); }
        if (stats.Min != null) { writer.WriteFieldBegin(2, ThriftType.Binary); writer.WriteBinary(stats.Min); }
        if (stats.NullCount.HasValue) { writer.WriteFieldBegin(3, ThriftType.I64); writer.WriteI64(stats.NullCount.Value); }
        if (stats.DistinctCount.HasValue) { writer.WriteFieldBegin(4, ThriftType.I64); writer.WriteI64(stats.DistinctCount.Value); }
        if (stats.MaxValue != null) { writer.WriteFieldBegin(5, ThriftType.Binary); writer.WriteBinary(stats.MaxValue); }
        if (stats.MinValue != null) { writer.WriteFieldBegin(6, ThriftType.Binary); writer.WriteBinary(stats.MinValue); }
        if (stats.IsMaxValueExact.HasValue) writer.WriteBool(7, stats.IsMaxValueExact.Value);
        if (stats.IsMinValueExact.HasValue) writer.WriteBool(8, stats.IsMinValueExact.Value);
        writer.WriteStructEnd();
    }

    private static ParquetStatistics ReadStatistics(ThriftCompactReader reader)
    {
        var stats = new ParquetStatistics();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fId, out var type))
        {
            switch (fId)
            {
                case 1: stats.Max = reader.ReadBinary(); break;
                case 2: stats.Min = reader.ReadBinary(); break;
                case 3: stats.NullCount = reader.ReadI64(); break;
                case 4: stats.DistinctCount = reader.ReadI64(); break;
                case 5: stats.MaxValue = reader.ReadBinary(); break;
                case 6: stats.MinValue = reader.ReadBinary(); break;
                case 7: stats.IsMaxValueExact = type == ThriftType.BooleanTrue; break;
                case 8: stats.IsMinValueExact = type == ThriftType.BooleanTrue; break;
                default: reader.Skip(type); break;
            }
        }
        return stats;
    }

    private static ParquetStatistics ReadStatistics(ref ThriftSpanReader reader)
    {
        var stats = new ParquetStatistics();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fId, out var type))
        {
            switch (fId)
            {
                case 1: stats.Max = reader.ReadBinary(); break;
                case 2: stats.Min = reader.ReadBinary(); break;
                case 3: stats.NullCount = reader.ReadI64(); break;
                case 4: stats.DistinctCount = reader.ReadI64(); break;
                case 5: stats.MaxValue = reader.ReadBinary(); break;
                case 6: stats.MinValue = reader.ReadBinary(); break;
                case 7: stats.IsMaxValueExact = type == ThriftType.BooleanTrue; break;
                case 8: stats.IsMinValueExact = type == ThriftType.BooleanTrue; break;
                default: reader.Skip(type); break;
            }
        }
        return stats;
    }

    private static void WriteRowGroup(ThriftCompactWriter writer, RowGroup rg)
    {
        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.List);
        writer.WriteListBegin(ThriftType.Struct, rg.Columns.Count);
        foreach (var col in rg.Columns) WriteColumnChunk(writer, col);

        writer.WriteFieldBegin(2, ThriftType.I64);
        writer.WriteI64(rg.TotalByteSize);

        writer.WriteFieldBegin(3, ThriftType.I64);
        writer.WriteI64(rg.NumRows);

        if (rg.SortingColumns != null && rg.SortingColumns.Count > 0)
        {
            writer.WriteFieldBegin(4, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, rg.SortingColumns.Count);
            foreach (var sc in rg.SortingColumns)
            {
                writer.WriteStructBegin();
                writer.WriteFieldBegin(1, ThriftType.I32); writer.WriteI32(sc.ColumnIdx);
                writer.WriteBool(2, sc.Descending);
                writer.WriteBool(3, sc.NullsFirst);
                writer.WriteStructEnd();
            }
        }

        if (rg.FileOffset.HasValue) { writer.WriteFieldBegin(5, ThriftType.I64); writer.WriteI64(rg.FileOffset.Value); }
        if (rg.TotalCompressedSize.HasValue) { writer.WriteFieldBegin(6, ThriftType.I64); writer.WriteI64(rg.TotalCompressedSize.Value); }
        if (rg.Ordinal.HasValue) { writer.WriteFieldBegin(7, ThriftType.I16); writer.WriteI16(rg.Ordinal.Value); }

        writer.WriteStructEnd();
    }

    private static void WriteRowGroup(ref ThriftBufferWriter writer, RowGroup rg)
    {
        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.List);
        writer.WriteListBegin(ThriftType.Struct, rg.Columns.Count);
        foreach (var col in rg.Columns) WriteColumnChunk(ref writer, col);

        writer.WriteFieldBegin(2, ThriftType.I64);
        writer.WriteI64(rg.TotalByteSize);

        writer.WriteFieldBegin(3, ThriftType.I64);
        writer.WriteI64(rg.NumRows);

        if (rg.SortingColumns != null && rg.SortingColumns.Count > 0)
        {
            writer.WriteFieldBegin(4, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, rg.SortingColumns.Count);
            foreach (var sc in rg.SortingColumns)
            {
                writer.WriteStructBegin();
                writer.WriteFieldBegin(1, ThriftType.I32); writer.WriteI32(sc.ColumnIdx);
                writer.WriteBool(2, sc.Descending);
                writer.WriteBool(3, sc.NullsFirst);
                writer.WriteStructEnd();
            }
        }

        if (rg.FileOffset.HasValue) { writer.WriteFieldBegin(5, ThriftType.I64); writer.WriteI64(rg.FileOffset.Value); }
        if (rg.TotalCompressedSize.HasValue) { writer.WriteFieldBegin(6, ThriftType.I64); writer.WriteI64(rg.TotalCompressedSize.Value); }
        if (rg.Ordinal.HasValue) { writer.WriteFieldBegin(7, ThriftType.I16); writer.WriteI16(rg.Ordinal.Value); }

        writer.WriteStructEnd();
    }

    private static void WriteColumnChunk(ThriftCompactWriter writer, ColumnChunk col)
    {
        writer.WriteStructBegin();
        if (col.FilePath != null) { writer.WriteFieldBegin(1, ThriftType.Binary); writer.WriteString(col.FilePath); }
        writer.WriteFieldBegin(2, ThriftType.I64);
        writer.WriteI64(col.FileOffset);

        if (col.MetaData != null)
        {
            writer.WriteFieldBegin(3, ThriftType.Struct);
            WriteColumnMetaData(writer, col.MetaData);
        }

        if (col.OffsetIndexOffset.HasValue) { writer.WriteFieldBegin(4, ThriftType.I64); writer.WriteI64(col.OffsetIndexOffset.Value); }
        if (col.OffsetIndexLength.HasValue) { writer.WriteFieldBegin(5, ThriftType.I32); writer.WriteI32(col.OffsetIndexLength.Value); }
        if (col.ColumnIndexOffset.HasValue) { writer.WriteFieldBegin(6, ThriftType.I64); writer.WriteI64(col.ColumnIndexOffset.Value); }
        if (col.ColumnIndexLength.HasValue) { writer.WriteFieldBegin(7, ThriftType.I32); writer.WriteI32(col.ColumnIndexLength.Value); }

        writer.WriteStructEnd();
    }

    private static void WriteColumnChunk(ref ThriftBufferWriter writer, ColumnChunk col)
    {
        writer.WriteStructBegin();
        if (col.FilePath != null) { writer.WriteFieldBegin(1, ThriftType.Binary); writer.WriteString(col.FilePath); }
        writer.WriteFieldBegin(2, ThriftType.I64);
        writer.WriteI64(col.FileOffset);

        if (col.MetaData != null)
        {
            writer.WriteFieldBegin(3, ThriftType.Struct);
            WriteColumnMetaData(ref writer, col.MetaData);
        }

        if (col.OffsetIndexOffset.HasValue) { writer.WriteFieldBegin(4, ThriftType.I64); writer.WriteI64(col.OffsetIndexOffset.Value); }
        if (col.OffsetIndexLength.HasValue) { writer.WriteFieldBegin(5, ThriftType.I32); writer.WriteI32(col.OffsetIndexLength.Value); }
        if (col.ColumnIndexOffset.HasValue) { writer.WriteFieldBegin(6, ThriftType.I64); writer.WriteI64(col.ColumnIndexOffset.Value); }
        if (col.ColumnIndexLength.HasValue) { writer.WriteFieldBegin(7, ThriftType.I32); writer.WriteI32(col.ColumnIndexLength.Value); }

        writer.WriteStructEnd();
    }

    private static void WriteColumnMetaData(ThriftCompactWriter writer, ColumnMetaData m)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32); writer.WriteI32((int)m.Type);

        writer.WriteFieldBegin(2, ThriftType.List);
        writer.WriteListBegin(ThriftType.I32, m.Encodings.Count);
        foreach (var enc in m.Encodings) writer.WriteI32((int)enc);

        writer.WriteFieldBegin(3, ThriftType.List);
        writer.WriteListBegin(ThriftType.Binary, m.PathInSchema.Count);
        foreach (var p in m.PathInSchema) writer.WriteString(p);

        writer.WriteFieldBegin(4, ThriftType.I32); writer.WriteI32((int)m.Codec);
        writer.WriteFieldBegin(5, ThriftType.I64); writer.WriteI64(m.NumValues);
        writer.WriteFieldBegin(6, ThriftType.I64); writer.WriteI64(m.TotalUncompressedSize);
        writer.WriteFieldBegin(7, ThriftType.I64); writer.WriteI64(m.TotalCompressedSize);

        if (m.KeyValueMetadata != null && m.KeyValueMetadata.Count > 0)
        {
            writer.WriteFieldBegin(8, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, m.KeyValueMetadata.Count);
            foreach (var kv in m.KeyValueMetadata) WriteKeyValue(writer, kv);
        }

        writer.WriteFieldBegin(9, ThriftType.I64); writer.WriteI64(m.DataPageOffset);
        if (m.IndexPageOffset.HasValue) { writer.WriteFieldBegin(10, ThriftType.I64); writer.WriteI64(m.IndexPageOffset.Value); }
        if (m.DictionaryPageOffset.HasValue) { writer.WriteFieldBegin(11, ThriftType.I64); writer.WriteI64(m.DictionaryPageOffset.Value); }
        if (m.Statistics != null) { writer.WriteFieldBegin(12, ThriftType.Struct); WriteStatistics(writer, m.Statistics); }

        if (m.EncodingStats != null && m.EncodingStats.Count > 0)
        {
            writer.WriteFieldBegin(13, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, m.EncodingStats.Count);
            foreach (var es in m.EncodingStats)
            {
                writer.WriteStructBegin();
                writer.WriteFieldBegin(1, ThriftType.I32); writer.WriteI32((int)es.PageType);
                writer.WriteFieldBegin(2, ThriftType.I32); writer.WriteI32((int)es.Encoding);
                writer.WriteFieldBegin(3, ThriftType.I32); writer.WriteI32(es.Count);
                writer.WriteStructEnd();
            }
        }

        if (m.BloomFilterOffset.HasValue) { writer.WriteFieldBegin(14, ThriftType.I64); writer.WriteI64(m.BloomFilterOffset.Value); }
        if (m.BloomFilterLength.HasValue) { writer.WriteFieldBegin(15, ThriftType.I32); writer.WriteI32(m.BloomFilterLength.Value); }

        writer.WriteStructEnd();
    }

    private static void WriteColumnMetaData(ref ThriftBufferWriter writer, ColumnMetaData m)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32); writer.WriteI32((int)m.Type);

        writer.WriteFieldBegin(2, ThriftType.List);
        writer.WriteListBegin(ThriftType.I32, m.Encodings.Count);
        foreach (var enc in m.Encodings) writer.WriteI32((int)enc);

        writer.WriteFieldBegin(3, ThriftType.List);
        writer.WriteListBegin(ThriftType.Binary, m.PathInSchema.Count);
        foreach (var p in m.PathInSchema) writer.WriteString(p);

        writer.WriteFieldBegin(4, ThriftType.I32); writer.WriteI32((int)m.Codec);
        writer.WriteFieldBegin(5, ThriftType.I64); writer.WriteI64(m.NumValues);
        writer.WriteFieldBegin(6, ThriftType.I64); writer.WriteI64(m.TotalUncompressedSize);
        writer.WriteFieldBegin(7, ThriftType.I64); writer.WriteI64(m.TotalCompressedSize);

        if (m.KeyValueMetadata != null && m.KeyValueMetadata.Count > 0)
        {
            writer.WriteFieldBegin(8, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, m.KeyValueMetadata.Count);
            foreach (var kv in m.KeyValueMetadata) WriteKeyValue(ref writer, kv);
        }

        writer.WriteFieldBegin(9, ThriftType.I64); writer.WriteI64(m.DataPageOffset);
        if (m.IndexPageOffset.HasValue) { writer.WriteFieldBegin(10, ThriftType.I64); writer.WriteI64(m.IndexPageOffset.Value); }
        if (m.DictionaryPageOffset.HasValue) { writer.WriteFieldBegin(11, ThriftType.I64); writer.WriteI64(m.DictionaryPageOffset.Value); }
        if (m.Statistics != null) { writer.WriteFieldBegin(12, ThriftType.Struct); WriteStatistics(ref writer, m.Statistics); }

        if (m.EncodingStats != null && m.EncodingStats.Count > 0)
        {
            writer.WriteFieldBegin(13, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, m.EncodingStats.Count);
            foreach (var es in m.EncodingStats)
            {
                writer.WriteStructBegin();
                writer.WriteFieldBegin(1, ThriftType.I32); writer.WriteI32((int)es.PageType);
                writer.WriteFieldBegin(2, ThriftType.I32); writer.WriteI32((int)es.Encoding);
                writer.WriteFieldBegin(3, ThriftType.I32); writer.WriteI32(es.Count);
                writer.WriteStructEnd();
            }
        }

        if (m.BloomFilterOffset.HasValue) { writer.WriteFieldBegin(14, ThriftType.I64); writer.WriteI64(m.BloomFilterOffset.Value); }
        if (m.BloomFilterLength.HasValue) { writer.WriteFieldBegin(15, ThriftType.I32); writer.WriteI32(m.BloomFilterLength.Value); }

        writer.WriteStructEnd();
    }

    private static void WriteKeyValue(ThriftCompactWriter writer, ParquetKeyValue kv)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.Binary);
        writer.WriteString(kv.Key);
        if (kv.Value != null) { writer.WriteFieldBegin(2, ThriftType.Binary); writer.WriteString(kv.Value); }
        writer.WriteStructEnd();
    }

    private static void WriteKeyValue(ref ThriftBufferWriter writer, ParquetKeyValue kv)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.Binary);
        writer.WriteString(kv.Key);
        if (kv.Value != null) { writer.WriteFieldBegin(2, ThriftType.Binary); writer.WriteString(kv.Value); }
        writer.WriteStructEnd();
    }

    private static List<ParquetKeyValue> ReadKeyValues(ThriftCompactReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var list = new List<ParquetKeyValue>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var kv = new ParquetKeyValue();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: kv.Key = reader.ReadString(); break;
                    case 2: kv.Value = reader.ReadString(); break;
                    default: reader.Skip(fType); break;
                }
            }
            list.Add(kv);
        }
        return list;
    }

    private static List<ParquetKeyValue> ReadKeyValues(ref ThriftSpanReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var list = new List<ParquetKeyValue>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var kv = new ParquetKeyValue();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: kv.Key = reader.ReadString(); break;
                    case 2: kv.Value = reader.ReadString(); break;
                    default: reader.Skip(fType); break;
                }
            }
            list.Add(kv);
        }
        return list;
    }

    private static List<SchemaElement> ReadSchema(ThriftCompactReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var list = new List<SchemaElement>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var elem = new SchemaElement();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: elem.Type = (ParquetType)reader.ReadI32(); break;
                    case 2: elem.TypeLength = reader.ReadI32(); break;
                    case 3: elem.RepetitionType = (FieldRepetitionType)reader.ReadI32(); break;
                    case 4: elem.Name = reader.ReadString(); break;
                    case 5: elem.NumChildren = reader.ReadI32(); break;
                    case 6: elem.ConvertedType = reader.ReadI32(); break;
                    case 7: elem.Scale = reader.ReadI32(); break;
                    case 8: elem.Precision = reader.ReadI32(); break;
                    case 9: elem.FieldId = reader.ReadI32(); break;
                    case 10: elem.LogicalType = ReadLogicalType(reader); break;
                    default: reader.Skip(fType); break;
                }
            }
            list.Add(elem);
        }
        return list;
    }

    private static List<SchemaElement> ReadSchema(ref ThriftSpanReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var list = new List<SchemaElement>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var elem = new SchemaElement();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: elem.Type = (ParquetType)reader.ReadI32(); break;
                    case 2: elem.TypeLength = reader.ReadI32(); break;
                    case 3: elem.RepetitionType = (FieldRepetitionType)reader.ReadI32(); break;
                    case 4: elem.Name = reader.ReadString(); break;
                    case 5: elem.NumChildren = reader.ReadI32(); break;
                    case 6: elem.ConvertedType = reader.ReadI32(); break;
                    case 7: elem.Scale = reader.ReadI32(); break;
                    case 8: elem.Precision = reader.ReadI32(); break;
                    case 9: elem.FieldId = reader.ReadI32(); break;
                    case 10: elem.LogicalType = ReadLogicalType(ref reader); break;
                    default: reader.Skip(fType); break;
                }
            }
            list.Add(elem);
        }
        return list;
    }

    private static ParquetLogicalType ReadLogicalType(ThriftCompactReader reader)
    {
        var lt = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Unknown };
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fId, out var fType))
        {
            switch (fId)
            {
                case 1: lt.Kind = ParquetLogicalTypeKind.String; reader.Skip(fType); break;
                case 2: lt.Kind = ParquetLogicalTypeKind.Map; reader.Skip(fType); break;
                case 3: lt.Kind = ParquetLogicalTypeKind.List; reader.Skip(fType); break;
                case 4: lt.Kind = ParquetLogicalTypeKind.Enum; reader.Skip(fType); break;
                case 5:
                    lt.Kind = ParquetLogicalTypeKind.Decimal;
                    reader.ReadStructBegin();
                    while (reader.ReadFieldBegin(out short df, out var dt))
                    {
                        if (df == 1) lt.Scale = reader.ReadI32();
                        else if (df == 2) lt.Precision = reader.ReadI32();
                        else reader.Skip(dt);
                    }
                    break;
                case 6: lt.Kind = ParquetLogicalTypeKind.Date; reader.Skip(fType); break;
                case 7:
                    lt.Kind = ParquetLogicalTypeKind.Time;
                    ReadTimeFields(reader, lt);
                    break;
                case 8:
                    lt.Kind = ParquetLogicalTypeKind.Timestamp;
                    ReadTimeFields(reader, lt);
                    break;
                case 10:
                    lt.Kind = ParquetLogicalTypeKind.Integer;
                    reader.ReadStructBegin();
                    while (reader.ReadFieldBegin(out short inf, out var intType))
                    {
                        if (inf == 1) lt.BitWidth = unchecked((sbyte)reader.ReadByte());
                        else if (inf == 2) lt.IsSigned = intType == ThriftType.BooleanTrue;
                        else reader.Skip(intType);
                    }
                    break;
                case 11: lt.Kind = ParquetLogicalTypeKind.Unknown; reader.Skip(fType); break;
                case 12: lt.Kind = ParquetLogicalTypeKind.Json; reader.Skip(fType); break;
                case 13: lt.Kind = ParquetLogicalTypeKind.Bson; reader.Skip(fType); break;
                case 14: lt.Kind = ParquetLogicalTypeKind.Uuid; reader.Skip(fType); break;
                case 15: lt.Kind = ParquetLogicalTypeKind.Float16; reader.Skip(fType); break;
                default: reader.Skip(fType); break;
            }
        }
        return lt;
    }

    private static ParquetLogicalType ReadLogicalType(ref ThriftSpanReader reader)
    {
        var lt = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Unknown };
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fId, out var fType))
        {
            switch (fId)
            {
                case 1: lt.Kind = ParquetLogicalTypeKind.String; reader.Skip(fType); break;
                case 2: lt.Kind = ParquetLogicalTypeKind.Map; reader.Skip(fType); break;
                case 3: lt.Kind = ParquetLogicalTypeKind.List; reader.Skip(fType); break;
                case 4: lt.Kind = ParquetLogicalTypeKind.Enum; reader.Skip(fType); break;
                case 5:
                    lt.Kind = ParquetLogicalTypeKind.Decimal;
                    reader.ReadStructBegin();
                    while (reader.ReadFieldBegin(out short df, out var dt))
                    {
                        if (df == 1) lt.Scale = reader.ReadI32();
                        else if (df == 2) lt.Precision = reader.ReadI32();
                        else reader.Skip(dt);
                    }
                    break;
                case 6: lt.Kind = ParquetLogicalTypeKind.Date; reader.Skip(fType); break;
                case 7:
                    lt.Kind = ParquetLogicalTypeKind.Time;
                    ReadTimeFields(ref reader, lt);
                    break;
                case 8:
                    lt.Kind = ParquetLogicalTypeKind.Timestamp;
                    ReadTimeFields(ref reader, lt);
                    break;
                case 10:
                    lt.Kind = ParquetLogicalTypeKind.Integer;
                    reader.ReadStructBegin();
                    while (reader.ReadFieldBegin(out short inf, out var intType))
                    {
                        if (inf == 1) lt.BitWidth = unchecked((sbyte)reader.ReadByte());
                        else if (inf == 2) lt.IsSigned = intType == ThriftType.BooleanTrue;
                        else reader.Skip(intType);
                    }
                    break;
                case 11: lt.Kind = ParquetLogicalTypeKind.Unknown; reader.Skip(fType); break;
                case 12: lt.Kind = ParquetLogicalTypeKind.Json; reader.Skip(fType); break;
                case 13: lt.Kind = ParquetLogicalTypeKind.Bson; reader.Skip(fType); break;
                case 14: lt.Kind = ParquetLogicalTypeKind.Uuid; reader.Skip(fType); break;
                case 15: lt.Kind = ParquetLogicalTypeKind.Float16; reader.Skip(fType); break;
                default: reader.Skip(fType); break;
            }
        }
        return lt;
    }

    private static void ReadTimeFields(ThriftCompactReader reader, ParquetLogicalType lt)
    {
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short tf, out var tt))
        {
            if (tf == 1)
            {
                lt.IsAdjustedToUtc = tt == ThriftType.BooleanTrue;
            }
            else if (tf == 2)
            {
                reader.ReadStructBegin();
                while (reader.ReadFieldBegin(out short uf, out var ut))
                {
                    if (uf >= 1 && uf <= 3) lt.TimeUnit = (ParquetTimeUnit)(uf - 1);
                    reader.Skip(ut);
                }
            }
            else
            {
                reader.Skip(tt);
            }
        }
    }

    private static void ReadTimeFields(ref ThriftSpanReader reader, ParquetLogicalType lt)
    {
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short tf, out var tt))
        {
            if (tf == 1)
            {
                lt.IsAdjustedToUtc = tt == ThriftType.BooleanTrue;
            }
            else if (tf == 2)
            {
                reader.ReadStructBegin();
                while (reader.ReadFieldBegin(out short uf, out var ut))
                {
                    if (uf >= 1 && uf <= 3) lt.TimeUnit = (ParquetTimeUnit)(uf - 1);
                    reader.Skip(ut);
                }
            }
            else
            {
                reader.Skip(tt);
            }
        }
    }

    private static List<RowGroup> ReadRowGroups(ThriftCompactReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var rowGroups = new List<RowGroup>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var rg = new RowGroup();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: rg.Columns = ReadColumns(reader); break;
                    case 2: rg.TotalByteSize = reader.ReadI64(); break;
                    case 3: rg.NumRows = reader.ReadI64(); break;
                    case 4:
                        reader.ReadListBegin(out _, out int scCount);
                        rg.SortingColumns = new List<SortingColumn>(scCount);
                        for (int s = 0; s < scCount; s++)
                        {
                            var sc = new SortingColumn();
                            reader.ReadStructBegin();
                            while (reader.ReadFieldBegin(out short sf, out var st))
                            {
                                if (sf == 1) sc.ColumnIdx = reader.ReadI32();
                                else if (sf == 2) sc.Descending = st == ThriftType.BooleanTrue;
                                else if (sf == 3) sc.NullsFirst = st == ThriftType.BooleanTrue;
                                else reader.Skip(st);
                            }
                            rg.SortingColumns.Add(sc);
                        }
                        break;
                    case 5: rg.FileOffset = reader.ReadI64(); break;
                    case 6: rg.TotalCompressedSize = reader.ReadI64(); break;
                    case 7: rg.Ordinal = reader.ReadI16(); break;
                    default: reader.Skip(fType); break;
                }
            }
            rowGroups.Add(rg);
        }
        return rowGroups;
    }

    private static List<RowGroup> ReadRowGroups(ref ThriftSpanReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var rowGroups = new List<RowGroup>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var rg = new RowGroup();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: rg.Columns = ReadColumns(ref reader); break;
                    case 2: rg.TotalByteSize = reader.ReadI64(); break;
                    case 3: rg.NumRows = reader.ReadI64(); break;
                    case 4:
                        reader.ReadListBegin(out _, out int scCount);
                        rg.SortingColumns = new List<SortingColumn>(scCount);
                        for (int s = 0; s < scCount; s++)
                        {
                            var sc = new SortingColumn();
                            reader.ReadStructBegin();
                            while (reader.ReadFieldBegin(out short sf, out var st))
                            {
                                if (sf == 1) sc.ColumnIdx = reader.ReadI32();
                                else if (sf == 2) sc.Descending = st == ThriftType.BooleanTrue;
                                else if (sf == 3) sc.NullsFirst = st == ThriftType.BooleanTrue;
                                else reader.Skip(st);
                            }
                            rg.SortingColumns.Add(sc);
                        }
                        break;
                    case 5: rg.FileOffset = reader.ReadI64(); break;
                    case 6: rg.TotalCompressedSize = reader.ReadI64(); break;
                    case 7: rg.Ordinal = reader.ReadI16(); break;
                    default: reader.Skip(fType); break;
                }
            }
            rowGroups.Add(rg);
        }
        return rowGroups;
    }

    private static List<ColumnChunk> ReadColumns(ThriftCompactReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var cols = new List<ColumnChunk>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var chunk = new ColumnChunk();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: chunk.FilePath = reader.ReadString(); break;
                    case 2: chunk.FileOffset = reader.ReadI64(); break;
                    case 3: chunk.MetaData = ReadColumnMetaData(reader); break;
                    case 4: chunk.OffsetIndexOffset = reader.ReadI64(); break;
                    case 5: chunk.OffsetIndexLength = reader.ReadI32(); break;
                    case 6: chunk.ColumnIndexOffset = reader.ReadI64(); break;
                    case 7: chunk.ColumnIndexLength = reader.ReadI32(); break;
                    default: reader.Skip(fType); break;
                }
            }
            cols.Add(chunk);
        }
        return cols;
    }

    private static List<ColumnChunk> ReadColumns(ref ThriftSpanReader reader)
    {
        reader.ReadListBegin(out _, out int size);
        var cols = new List<ColumnChunk>(Math.Min(size, 4096));
        for (int i = 0; i < size; i++)
        {
            var chunk = new ColumnChunk();
            reader.ReadStructBegin();
            while (reader.ReadFieldBegin(out short fId, out var fType))
            {
                switch (fId)
                {
                    case 1: chunk.FilePath = reader.ReadString(); break;
                    case 2: chunk.FileOffset = reader.ReadI64(); break;
                    case 3: chunk.MetaData = ReadColumnMetaData(ref reader); break;
                    case 4: chunk.OffsetIndexOffset = reader.ReadI64(); break;
                    case 5: chunk.OffsetIndexLength = reader.ReadI32(); break;
                    case 6: chunk.ColumnIndexOffset = reader.ReadI64(); break;
                    case 7: chunk.ColumnIndexLength = reader.ReadI32(); break;
                    default: reader.Skip(fType); break;
                }
            }
            cols.Add(chunk);
        }
        return cols;
    }

    private static ColumnMetaData ReadColumnMetaData(ThriftCompactReader reader)
    {
        var meta = new ColumnMetaData();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fId, out var fType))
        {
            switch (fId)
            {
                case 1: meta.Type = (ParquetType)reader.ReadI32(); break;
                case 2:
                    reader.ReadListBegin(out _, out int encCount);
                    for (int j = 0; j < encCount; j++) meta.Encodings.Add((ParquetEncoding)reader.ReadI32());
                    break;
                case 3:
                    reader.ReadListBegin(out _, out int pathCount);
                    for (int j = 0; j < pathCount; j++) meta.PathInSchema.Add(reader.ReadString());
                    break;
                case 4: meta.Codec = (CompressionCodec)reader.ReadI32(); break;
                case 5: meta.NumValues = reader.ReadI64(); break;
                case 6: meta.TotalUncompressedSize = reader.ReadI64(); break;
                case 7: meta.TotalCompressedSize = reader.ReadI64(); break;
                case 8: meta.KeyValueMetadata = ReadKeyValues(reader); break;
                case 9: meta.DataPageOffset = reader.ReadI64(); break;
                case 10: meta.IndexPageOffset = reader.ReadI64(); break;
                case 11: meta.DictionaryPageOffset = reader.ReadI64(); break;
                case 12: meta.Statistics = ReadStatistics(reader); break;
                case 13:
                    reader.ReadListBegin(out _, out int esCount);
                    meta.EncodingStats = new List<PageEncodingStats>(esCount);
                    for (int j = 0; j < esCount; j++)
                    {
                        var es = new PageEncodingStats();
                        reader.ReadStructBegin();
                        while (reader.ReadFieldBegin(out short ef, out var et))
                        {
                            if (ef == 1) es.PageType = (PageType)reader.ReadI32();
                            else if (ef == 2) es.Encoding = (ParquetEncoding)reader.ReadI32();
                            else if (ef == 3) es.Count = reader.ReadI32();
                            else reader.Skip(et);
                        }
                        meta.EncodingStats.Add(es);
                    }
                    break;
                case 14: meta.BloomFilterOffset = reader.ReadI64(); break;
                case 15: meta.BloomFilterLength = reader.ReadI32(); break;
                default: reader.Skip(fType); break;
            }
        }
        return meta;
    }

    private static ColumnMetaData ReadColumnMetaData(ref ThriftSpanReader reader)
    {
        var meta = new ColumnMetaData();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fId, out var fType))
        {
            switch (fId)
            {
                case 1: meta.Type = (ParquetType)reader.ReadI32(); break;
                case 2:
                    reader.ReadListBegin(out _, out int encCount);
                    for (int j = 0; j < encCount; j++) meta.Encodings.Add((ParquetEncoding)reader.ReadI32());
                    break;
                case 3:
                    reader.ReadListBegin(out _, out int pathCount);
                    for (int j = 0; j < pathCount; j++) meta.PathInSchema.Add(reader.ReadString());
                    break;
                case 4: meta.Codec = (CompressionCodec)reader.ReadI32(); break;
                case 5: meta.NumValues = reader.ReadI64(); break;
                case 6: meta.TotalUncompressedSize = reader.ReadI64(); break;
                case 7: meta.TotalCompressedSize = reader.ReadI64(); break;
                case 8: meta.KeyValueMetadata = ReadKeyValues(ref reader); break;
                case 9: meta.DataPageOffset = reader.ReadI64(); break;
                case 10: meta.IndexPageOffset = reader.ReadI64(); break;
                case 11: meta.DictionaryPageOffset = reader.ReadI64(); break;
                case 12: meta.Statistics = ReadStatistics(ref reader); break;
                case 13:
                    reader.ReadListBegin(out _, out int esCount);
                    meta.EncodingStats = new List<PageEncodingStats>(esCount);
                    for (int j = 0; j < esCount; j++)
                    {
                        var es = new PageEncodingStats();
                        reader.ReadStructBegin();
                        while (reader.ReadFieldBegin(out short ef, out var et))
                        {
                            if (ef == 1) es.PageType = (PageType)reader.ReadI32();
                            else if (ef == 2) es.Encoding = (ParquetEncoding)reader.ReadI32();
                            else if (ef == 3) es.Count = reader.ReadI32();
                            else reader.Skip(et);
                        }
                        meta.EncodingStats.Add(es);
                    }
                    break;
                case 14: meta.BloomFilterOffset = reader.ReadI64(); break;
                case 15: meta.BloomFilterLength = reader.ReadI32(); break;
                default: reader.Skip(fType); break;
            }
        }
        return meta;
    }
}
