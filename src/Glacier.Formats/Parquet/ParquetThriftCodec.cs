namespace Glacier.Formats.Parquet;

using System;
using System.Buffers;
using System.Collections.Generic;

/// <summary>
/// Pure C# Thrift serializer and deserializer for Parquet <see cref="PageHeader"/>, <see cref="FileMetaData"/>,
/// <see cref="ColumnIndex"/>, <see cref="OffsetIndex"/>, and <see cref="BloomFilterHeader"/> structures.
/// </summary>
public static partial class ParquetThriftCodec
{
    /// <summary>
    /// Writes a Parquet <see cref="PageHeader"/> to a <see cref="ThriftCompactWriter"/>.
    /// </summary>
    /// <param name="writer">The Thrift Compact Protocol writer.</param>
    /// <param name="header">The page header to serialize.</param>
    public static void WritePageHeader(ThriftCompactWriter writer, PageHeader header)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(header);

        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32((int)header.Type);

        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32(header.UncompressedPageSize);

        writer.WriteFieldBegin(3, ThriftType.I32);
        writer.WriteI32(header.CompressedPageSize);

        if (header.Crc.HasValue)
        {
            writer.WriteFieldBegin(4, ThriftType.I32);
            writer.WriteI32(header.Crc.Value);
        }

        if (header.DataPageHeader != null)
        {
            writer.WriteFieldBegin(5, ThriftType.Struct);
            WriteDataPageHeader(writer, header.DataPageHeader);
        }
        else if (header.DictionaryPageHeader != null)
        {
            writer.WriteFieldBegin(7, ThriftType.Struct);
            WriteDictionaryPageHeader(writer, header.DictionaryPageHeader);
        }
        else if (header.DataPageHeaderV2 != null)
        {
            writer.WriteFieldBegin(8, ThriftType.Struct);
            WriteDataPageHeaderV2(writer, header.DataPageHeaderV2);
        }

        writer.WriteStructEnd();
    }

    internal static void WritePageHeader(IBufferWriter<byte> bufferWriter, PageHeader header)
    {
        var writer = new ThriftBufferWriter(bufferWriter);
        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32((int)header.Type);

        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32(header.UncompressedPageSize);

        writer.WriteFieldBegin(3, ThriftType.I32);
        writer.WriteI32(header.CompressedPageSize);

        if (header.Crc.HasValue)
        {
            writer.WriteFieldBegin(4, ThriftType.I32);
            writer.WriteI32(header.Crc.Value);
        }

        if (header.DataPageHeader != null)
        {
            writer.WriteFieldBegin(5, ThriftType.Struct);
            WriteDataPageHeader(ref writer, header.DataPageHeader);
        }
        else if (header.DictionaryPageHeader != null)
        {
            writer.WriteFieldBegin(7, ThriftType.Struct);
            WriteDictionaryPageHeader(ref writer, header.DictionaryPageHeader);
        }
        else if (header.DataPageHeaderV2 != null)
        {
            writer.WriteFieldBegin(8, ThriftType.Struct);
            WriteDataPageHeaderV2(ref writer, header.DataPageHeaderV2);
        }

        writer.WriteStructEnd();
    }

    /// <summary>
    /// Reads a Parquet <see cref="PageHeader"/> from a <see cref="ThriftCompactReader"/>.
    /// </summary>
    /// <param name="reader">The Thrift Compact Protocol reader.</param>
    /// <returns>The deserialized <see cref="PageHeader"/>.</returns>
    public static PageHeader ReadPageHeader(ThriftCompactReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var header = new PageHeader();
        reader.ReadStructBegin();

        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    header.Type = (PageType)reader.ReadI32();
                    break;
                case 2:
                    header.UncompressedPageSize = reader.ReadI32();
                    break;
                case 3:
                    header.CompressedPageSize = reader.ReadI32();
                    break;
                case 4:
                    header.Crc = reader.ReadI32();
                    break;
                case 5:
                    header.DataPageHeader = ReadDataPageHeader(reader);
                    break;
                case 7:
                    header.DictionaryPageHeader = ReadDictionaryPageHeader(reader);
                    break;
                case 8:
                    header.DataPageHeaderV2 = ReadDataPageHeaderV2(reader);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        return header;
    }

    private static void WriteDataPageHeader(ThriftCompactWriter writer, DataPageHeader dph)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(dph.NumValues);
        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32((int)dph.Encoding);
        writer.WriteFieldBegin(3, ThriftType.I32);
        writer.WriteI32((int)dph.DefinitionLevelEncoding);
        writer.WriteFieldBegin(4, ThriftType.I32);
        writer.WriteI32((int)dph.RepetitionLevelEncoding);
        if (dph.Statistics != null)
        {
            writer.WriteFieldBegin(5, ThriftType.Struct);
            WriteStatistics(writer, dph.Statistics);
        }
        writer.WriteStructEnd();
    }

    private static void WriteDataPageHeader(ref ThriftBufferWriter writer, DataPageHeader dph)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(dph.NumValues);
        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32((int)dph.Encoding);
        writer.WriteFieldBegin(3, ThriftType.I32);
        writer.WriteI32((int)dph.DefinitionLevelEncoding);
        writer.WriteFieldBegin(4, ThriftType.I32);
        writer.WriteI32((int)dph.RepetitionLevelEncoding);
        if (dph.Statistics != null)
        {
            writer.WriteFieldBegin(5, ThriftType.Struct);
            WriteStatistics(ref writer, dph.Statistics);
        }
        writer.WriteStructEnd();
    }

    private static void WriteDictionaryPageHeader(ThriftCompactWriter writer, DictionaryPageHeader dph)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(dph.NumValues);
        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32((int)dph.Encoding);
        if (dph.IsSorted.HasValue)
        {
            writer.WriteBool(3, dph.IsSorted.Value);
        }
        writer.WriteStructEnd();
    }

    private static void WriteDictionaryPageHeader(ref ThriftBufferWriter writer, DictionaryPageHeader dph)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(dph.NumValues);
        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32((int)dph.Encoding);
        if (dph.IsSorted.HasValue)
        {
            writer.WriteBool(3, dph.IsSorted.Value);
        }
        writer.WriteStructEnd();
    }

    private static void WriteDataPageHeaderV2(ThriftCompactWriter writer, DataPageHeaderV2 dph)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(dph.NumValues);
        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32(dph.NumNulls);
        writer.WriteFieldBegin(3, ThriftType.I32);
        writer.WriteI32(dph.NumRows);
        writer.WriteFieldBegin(4, ThriftType.I32);
        writer.WriteI32((int)dph.Encoding);
        writer.WriteFieldBegin(5, ThriftType.I32);
        writer.WriteI32(dph.DefinitionLevelsByteLength);
        writer.WriteFieldBegin(6, ThriftType.I32);
        writer.WriteI32(dph.RepetitionLevelsByteLength);
        writer.WriteBool(7, dph.IsCompressed);
        if (dph.Statistics != null)
        {
            writer.WriteFieldBegin(8, ThriftType.Struct);
            WriteStatistics(writer, dph.Statistics);
        }
        writer.WriteStructEnd();
    }

    private static void WriteDataPageHeaderV2(ref ThriftBufferWriter writer, DataPageHeaderV2 dph)
    {
        writer.WriteStructBegin();
        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(dph.NumValues);
        writer.WriteFieldBegin(2, ThriftType.I32);
        writer.WriteI32(dph.NumNulls);
        writer.WriteFieldBegin(3, ThriftType.I32);
        writer.WriteI32(dph.NumRows);
        writer.WriteFieldBegin(4, ThriftType.I32);
        writer.WriteI32((int)dph.Encoding);
        writer.WriteFieldBegin(5, ThriftType.I32);
        writer.WriteI32(dph.DefinitionLevelsByteLength);
        writer.WriteFieldBegin(6, ThriftType.I32);
        writer.WriteI32(dph.RepetitionLevelsByteLength);
        writer.WriteBool(7, dph.IsCompressed);
        if (dph.Statistics != null)
        {
            writer.WriteFieldBegin(8, ThriftType.Struct);
            WriteStatistics(ref writer, dph.Statistics);
        }
        writer.WriteStructEnd();
    }

    private static DataPageHeader ReadDataPageHeader(ThriftCompactReader reader)
    {
        var dph = new DataPageHeader();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    dph.NumValues = reader.ReadI32();
                    break;
                case 2:
                    dph.Encoding = (ParquetEncoding)reader.ReadI32();
                    break;
                case 3:
                    dph.DefinitionLevelEncoding = (ParquetEncoding)reader.ReadI32();
                    break;
                case 4:
                    dph.RepetitionLevelEncoding = (ParquetEncoding)reader.ReadI32();
                    break;
                case 5:
                    dph.Statistics = ReadStatistics(reader);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }
        return dph;
    }

    private static DictionaryPageHeader ReadDictionaryPageHeader(ThriftCompactReader reader)
    {
        var dph = new DictionaryPageHeader();
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    dph.NumValues = reader.ReadI32();
                    break;
                case 2:
                    dph.Encoding = (ParquetEncoding)reader.ReadI32();
                    break;
                case 3:
                    dph.IsSorted = type == ThriftType.BooleanTrue;
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }
        return dph;
    }

    private static DataPageHeaderV2 ReadDataPageHeaderV2(ThriftCompactReader reader)
    {
        var dph = new DataPageHeaderV2 { IsCompressed = true };
        reader.ReadStructBegin();
        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    dph.NumValues = reader.ReadI32();
                    break;
                case 2:
                    dph.NumNulls = reader.ReadI32();
                    break;
                case 3:
                    dph.NumRows = reader.ReadI32();
                    break;
                case 4:
                    dph.Encoding = (ParquetEncoding)reader.ReadI32();
                    break;
                case 5:
                    dph.DefinitionLevelsByteLength = reader.ReadI32();
                    break;
                case 6:
                    dph.RepetitionLevelsByteLength = reader.ReadI32();
                    break;
                case 7:
                    dph.IsCompressed = type == ThriftType.BooleanTrue;
                    break;
                case 8:
                    dph.Statistics = ReadStatistics(reader);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }
        return dph;
    }

    /// <summary>
    /// Writes a Parquet <see cref="FileMetaData"/> footer to a <see cref="ThriftCompactWriter"/>.
    /// </summary>
    /// <param name="writer">The Thrift Compact Protocol writer.</param>
    /// <param name="meta">The file metadata to serialize.</param>
    public static void WriteFileMetaData(ThriftCompactWriter writer, FileMetaData meta)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(meta);

        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(meta.Version);

        writer.WriteFieldBegin(2, ThriftType.List);
        writer.WriteListBegin(ThriftType.Struct, meta.Schema.Count);
        foreach (var elem in meta.Schema)
        {
            WriteSchemaElement(writer, elem);
        }

        writer.WriteFieldBegin(3, ThriftType.I64);
        writer.WriteI64(meta.NumRows);

        writer.WriteFieldBegin(4, ThriftType.List);
        writer.WriteListBegin(ThriftType.Struct, meta.RowGroups.Count);
        foreach (var rg in meta.RowGroups)
        {
            WriteRowGroup(writer, rg);
        }

        if (meta.KeyValueMetadata != null && meta.KeyValueMetadata.Count > 0)
        {
            writer.WriteFieldBegin(5, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, meta.KeyValueMetadata.Count);
            foreach (var kv in meta.KeyValueMetadata)
            {
                WriteKeyValue(writer, kv);
            }
        }

        if (meta.CreatedBy != null)
        {
            writer.WriteFieldBegin(6, ThriftType.Binary);
            writer.WriteString(meta.CreatedBy);
        }

        writer.WriteStructEnd();
    }

    internal static void WriteFileMetaData(IBufferWriter<byte> bufferWriter, FileMetaData meta)
    {
        var writer = new ThriftBufferWriter(bufferWriter);
        writer.WriteStructBegin();

        writer.WriteFieldBegin(1, ThriftType.I32);
        writer.WriteI32(meta.Version);

        writer.WriteFieldBegin(2, ThriftType.List);
        writer.WriteListBegin(ThriftType.Struct, meta.Schema.Count);
        foreach (var elem in meta.Schema)
        {
            WriteSchemaElement(ref writer, elem);
        }

        writer.WriteFieldBegin(3, ThriftType.I64);
        writer.WriteI64(meta.NumRows);

        writer.WriteFieldBegin(4, ThriftType.List);
        writer.WriteListBegin(ThriftType.Struct, meta.RowGroups.Count);
        foreach (var rg in meta.RowGroups)
        {
            WriteRowGroup(ref writer, rg);
        }

        if (meta.KeyValueMetadata != null && meta.KeyValueMetadata.Count > 0)
        {
            writer.WriteFieldBegin(5, ThriftType.List);
            writer.WriteListBegin(ThriftType.Struct, meta.KeyValueMetadata.Count);
            foreach (var kv in meta.KeyValueMetadata)
            {
                WriteKeyValue(ref writer, kv);
            }
        }

        if (meta.CreatedBy != null)
        {
            writer.WriteFieldBegin(6, ThriftType.Binary);
            writer.WriteString(meta.CreatedBy);
        }

        writer.WriteStructEnd();
    }

    /// <summary>
    /// Reads a Parquet <see cref="FileMetaData"/> footer from a <see cref="ThriftCompactReader"/>.
    /// </summary>
    /// <param name="reader">The Thrift Compact Protocol reader.</param>
    /// <returns>The deserialized <see cref="FileMetaData"/>.</returns>
    public static FileMetaData ReadFileMetaData(ThriftCompactReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var meta = new FileMetaData();
        reader.ReadStructBegin();

        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    meta.Version = reader.ReadI32();
                    break;
                case 2:
                    meta.Schema = ReadSchema(reader);
                    break;
                case 3:
                    meta.NumRows = reader.ReadI64();
                    break;
                case 4:
                    meta.RowGroups = ReadRowGroups(reader);
                    break;
                case 5:
                    meta.KeyValueMetadata = ReadKeyValues(reader);
                    break;
                case 6:
                    meta.CreatedBy = reader.ReadString();
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        return meta;
    }

    internal static FileMetaData ReadFileMetaData(ReadOnlySpan<byte> metaSpan)
    {
        var reader = new ThriftSpanReader(metaSpan);
        var meta = new FileMetaData();
        reader.ReadStructBegin();

        while (reader.ReadFieldBegin(out short fieldId, out var type))
        {
            switch (fieldId)
            {
                case 1:
                    meta.Version = reader.ReadI32();
                    break;
                case 2:
                    meta.Schema = ReadSchema(ref reader);
                    break;
                case 3:
                    meta.NumRows = reader.ReadI64();
                    break;
                case 4:
                    meta.RowGroups = ReadRowGroups(ref reader);
                    break;
                case 5:
                    meta.KeyValueMetadata = ReadKeyValues(ref reader);
                    break;
                case 6:
                    meta.CreatedBy = reader.ReadString();
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        return meta;
    }
}
