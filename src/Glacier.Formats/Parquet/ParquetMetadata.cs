namespace Glacier.Formats.Parquet;

using System;
using System.Collections.Generic;

/// <summary>Parquet physical storage types.</summary>
public enum ParquetType
{
    /// <summary>1-bit boolean value.</summary>
    Boolean = 0,
    /// <summary>32-bit signed integer.</summary>
    Int32 = 1,
    /// <summary>64-bit signed integer.</summary>
    Int64 = 2,
    /// <summary>96-bit legacy timestamp integer.</summary>
    Int96 = 3,
    /// <summary>32-bit IEEE floating-point number.</summary>
    Float = 4,
    /// <summary>64-bit IEEE floating-point number.</summary>
    Double = 5,
    /// <summary>Variable-length byte array.</summary>
    ByteArray = 6,
    /// <summary>Fixed-length byte array.</summary>
    FixedLenByteArray = 7
}

/// <summary>Parquet schema field repetition types.</summary>
public enum FieldRepetitionType
{
    /// <summary>Non-nullable required field.</summary>
    Required = 0,
    /// <summary>Nullable optional field.</summary>
    Optional = 1,
    /// <summary>Repeated nested list or map field.</summary>
    Repeated = 2
}

/// <summary>Parquet page compression codecs.</summary>
public enum CompressionCodec
{
    /// <summary>Uncompressed page payload.</summary>
    Uncompressed = 0,
    /// <summary>Snappy block compression.</summary>
    Snappy = 1,
    /// <summary>Gzip compression.</summary>
    Gzip = 2,
    /// <summary>LZO compression.</summary>
    Lzo = 3,
    /// <summary>Brotli compression.</summary>
    Brotli = 4,
    /// <summary>Legacy Hadoop LZ4 compression.</summary>
    Lz4 = 5,
    /// <summary>Zstandard compression.</summary>
    Zstd = 6,
    /// <summary>Standard interoperable raw LZ4 block compression (parquet-format 2.9+).</summary>
    Lz4Raw = 7
}

/// <summary>Parquet data and level encodings.</summary>
public enum ParquetEncoding
{
    /// <summary>Plain unencoded values.</summary>
    Plain = 0,
    /// <summary>Legacy plain dictionary encoding.</summary>
    PlainDictionary = 2,
    /// <summary>Hybrid run-length and bit-packed encoding.</summary>
    Rle = 3,
    /// <summary>Bit-packed encoding.</summary>
    BitPacked = 4,
    /// <summary>Delta binary-packed integer encoding.</summary>
    DeltaBinaryPacked = 5,
    /// <summary>Delta length-prefixed byte-array encoding.</summary>
    DeltaLengthByteArray = 6,
    /// <summary>Delta byte-array prefix encoding.</summary>
    DeltaByteArray = 7,
    /// <summary>RLE dictionary index encoding.</summary>
    RleDictionary = 8,
    /// <summary>Byte-stream-split encoding for floating-point and fixed-width values.</summary>
    ByteStreamSplit = 9
}

/// <summary>Parquet page header types.</summary>
public enum PageType
{
    /// <summary>Parquet DataPage v1.</summary>
    DataPage = 0,
    /// <summary>Parquet column index page.</summary>
    IndexPage = 1,
    /// <summary>Parquet dictionary page.</summary>
    DictionaryPage = 2,
    /// <summary>Parquet DataPage v2.</summary>
    DataPageV2 = 3
}

/// <summary>Ordering of min/max values in a Parquet <see cref="ColumnIndex"/>.</summary>
public enum BoundaryOrder
{
    /// <summary>Page bounds are not ordered.</summary>
    Unordered = 0,
    /// <summary>Page bounds are ascending.</summary>
    Ascending = 1,
    /// <summary>Page bounds are descending.</summary>
    Descending = 2
}

/// <summary>Time precision unit for Parquet <c>TIME</c> and <c>TIMESTAMP</c> logical types.</summary>
public enum ParquetTimeUnit
{
    /// <summary>Milliseconds.</summary>
    Millis = 0,
    /// <summary>Microseconds.</summary>
    Micros = 1,
    /// <summary>Nanoseconds.</summary>
    Nanos = 2
}

/// <summary>Kind discriminator for Parquet <see cref="ParquetLogicalType"/> union values.</summary>
public enum ParquetLogicalTypeKind
{
    /// <summary>UTF-8 string.</summary>
    String = 1,
    /// <summary>Key-value map group.</summary>
    Map = 2,
    /// <summary>List group.</summary>
    List = 3,
    /// <summary>Enumeration string.</summary>
    Enum = 4,
    /// <summary>Fixed-point decimal.</summary>
    Decimal = 5,
    /// <summary>Calendar date (days since Unix epoch).</summary>
    Date = 6,
    /// <summary>Time of day.</summary>
    Time = 7,
    /// <summary>Timestamp.</summary>
    Timestamp = 8,
    /// <summary>Signed or unsigned integer with explicit bit-width.</summary>
    Integer = 9,
    /// <summary>Null / unknown type.</summary>
    Unknown = 10,
    /// <summary>UTF-8 JSON string.</summary>
    Json = 11,
    /// <summary>BSON binary payload.</summary>
    Bson = 12,
    /// <summary>16-byte UUID.</summary>
    Uuid = 13,
    /// <summary>2-byte IEEE 754 half-precision float.</summary>
    Float16 = 14
}

/// <summary>Parquet <c>LogicalType</c> union metadata on a <see cref="SchemaElement"/>.</summary>
public sealed class ParquetLogicalType
{
    /// <summary>Gets or sets the logical type discriminator.</summary>
    public ParquetLogicalTypeKind Kind { get; set; }
    /// <summary>Gets or sets decimal precision (when <see cref="Kind"/> is <see cref="ParquetLogicalTypeKind.Decimal"/>).</summary>
    public int Precision { get; set; }
    /// <summary>Gets or sets decimal scale (when <see cref="Kind"/> is <see cref="ParquetLogicalTypeKind.Decimal"/>).</summary>
    public int Scale { get; set; }
    /// <summary>Gets or sets integer bit width (8, 16, 32, or 64).</summary>
    public sbyte BitWidth { get; set; }
    /// <summary>Gets or sets whether an integer logical type is signed.</summary>
    public bool IsSigned { get; set; }
    /// <summary>Gets or sets whether a time/timestamp is adjusted to UTC.</summary>
    public bool IsAdjustedToUtc { get; set; }
    /// <summary>Gets or sets the time unit for time/timestamp logical types.</summary>
    public ParquetTimeUnit TimeUnit { get; set; }
}

/// <summary>Parquet key-value metadata pair.</summary>
public sealed class ParquetKeyValue
{
    /// <summary>Gets or sets the key.</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>Gets or sets the optional value.</summary>
    public string? Value { get; set; }
}

/// <summary>Parquet schema tree node metadata.</summary>
public sealed class SchemaElement
{
    /// <summary>Gets or sets the physical Parquet type for leaf columns.</summary>
    public ParquetType? Type { get; set; }
    /// <summary>Gets or sets the byte length for <see cref="ParquetType.FixedLenByteArray"/>.</summary>
    public int? TypeLength { get; set; }
    /// <summary>Gets or sets the repetition type (Required/Optional/Repeated).</summary>
    public FieldRepetitionType? RepetitionType { get; set; }
    /// <summary>Gets or sets the field or group name.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Gets or sets the number of child elements for group nodes.</summary>
    public int? NumChildren { get; set; }
    /// <summary>Gets or sets the optional legacy Parquet ConvertedType (field 6).</summary>
    public int? ConvertedType { get; set; }
    /// <summary>Gets or sets the optional decimal scale (field 7).</summary>
    public int? Scale { get; set; }
    /// <summary>Gets or sets the optional decimal precision (field 8).</summary>
    public int? Precision { get; set; }
    /// <summary>Gets or sets the optional schema field ID (field 9).</summary>
    public int? FieldId { get; set; }
    /// <summary>Gets or sets the optional Parquet <c>LogicalType</c> union (field 10).</summary>
    public ParquetLogicalType? LogicalType { get; set; }
}

/// <summary>Column chunk or page statistics for min/max predicate pushdown.</summary>
public sealed class ParquetStatistics
{
    /// <summary>Gets or sets legacy max bytes (field 1).</summary>
    public byte[]? Max { get; set; }
    /// <summary>Gets or sets legacy min bytes (field 2).</summary>
    public byte[]? Min { get; set; }
    /// <summary>Gets or sets the null count (field 3).</summary>
    public long? NullCount { get; set; }
    /// <summary>Gets or sets the distinct count (field 4).</summary>
    public long? DistinctCount { get; set; }
    /// <summary>Gets or sets canonical PLAIN-encoded max value bytes (field 5).</summary>
    public byte[]? MaxValue { get; set; }
    /// <summary>Gets or sets canonical PLAIN-encoded min value bytes (field 6).</summary>
    public byte[]? MinValue { get; set; }
    /// <summary>Gets or sets whether <see cref="MaxValue"/> is exact (field 7).</summary>
    public bool? IsMaxValueExact { get; set; }
    /// <summary>Gets or sets whether <see cref="MinValue"/> is exact (field 8).</summary>
    public bool? IsMinValueExact { get; set; }
}

/// <summary>Per-page encoding statistics entry in <see cref="ColumnMetaData"/>.</summary>
public sealed class PageEncodingStats
{
    /// <summary>Gets or sets the page type.</summary>
    public PageType PageType { get; set; }
    /// <summary>Gets or sets the encoding used.</summary>
    public ParquetEncoding Encoding { get; set; }
    /// <summary>Gets or sets the number of pages using this encoding.</summary>
    public int Count { get; set; }
}

/// <summary>Row-group sort order descriptor.</summary>
public sealed class SortingColumn
{
    /// <summary>Gets or sets the zero-based leaf column index.</summary>
    public int ColumnIdx { get; set; }
    /// <summary>Gets or sets whether the sort order is descending.</summary>
    public bool Descending { get; set; }
    /// <summary>Gets or sets whether nulls sort first.</summary>
    public bool NullsFirst { get; set; }
}

/// <summary>Metadata for a single Parquet column chunk within a row group.</summary>
public sealed class ColumnMetaData
{
    /// <summary>Gets or sets the physical Parquet type.</summary>
    public ParquetType Type { get; set; }
    /// <summary>Gets or sets the encodings used by pages in this chunk.</summary>
    public List<ParquetEncoding> Encodings { get; set; } = new();
    /// <summary>Gets or sets the column path in the schema.</summary>
    public List<string> PathInSchema { get; set; } = new();
    /// <summary>Gets or sets the compression codec used for pages in this chunk.</summary>
    public CompressionCodec Codec { get; set; }
    /// <summary>Gets or sets the number of logical values in this chunk.</summary>
    public long NumValues { get; set; }
    /// <summary>Gets or sets the total uncompressed size in bytes (headers + payloads).</summary>
    public long TotalUncompressedSize { get; set; }
    /// <summary>Gets or sets the total compressed size in bytes (headers + payloads).</summary>
    public long TotalCompressedSize { get; set; }
    /// <summary>Gets or sets optional per-column key-value metadata.</summary>
    public List<ParquetKeyValue>? KeyValueMetadata { get; set; }
    /// <summary>Gets or sets the file offset of the first data page.</summary>
    public long DataPageOffset { get; set; }
    /// <summary>Gets or sets the optional file offset of the legacy index page.</summary>
    public long? IndexPageOffset { get; set; }
    /// <summary>Gets or sets the optional file offset of the dictionary page.</summary>
    public long? DictionaryPageOffset { get; set; }
    /// <summary>Gets or sets the optional column chunk statistics.</summary>
    public ParquetStatistics? Statistics { get; set; }
    /// <summary>Gets or sets optional per-page encoding counts.</summary>
    public List<PageEncodingStats>? EncodingStats { get; set; }
    /// <summary>Gets or sets the optional byte offset of the Split Block Bloom Filter header.</summary>
    public long? BloomFilterOffset { get; set; }
    /// <summary>Gets or sets the optional total byte length of the Bloom filter block (header + bitset).</summary>
    public int? BloomFilterLength { get; set; }
}

/// <summary>A column chunk entry in a Parquet row group.</summary>
public sealed class ColumnChunk
{
    /// <summary>Gets or sets the optional external file path.</summary>
    public string? FilePath { get; set; }
    /// <summary>Gets or sets the file offset of the chunk.</summary>
    public long FileOffset { get; set; }
    /// <summary>Gets or sets the chunk metadata.</summary>
    public ColumnMetaData? MetaData { get; set; }
    /// <summary>Gets or sets the optional file offset of the <see cref="OffsetIndex"/>.</summary>
    public long? OffsetIndexOffset { get; set; }
    /// <summary>Gets or sets the optional byte length of the <see cref="OffsetIndex"/>.</summary>
    public int? OffsetIndexLength { get; set; }
    /// <summary>Gets or sets the optional file offset of the <see cref="ColumnIndex"/>.</summary>
    public long? ColumnIndexOffset { get; set; }
    /// <summary>Gets or sets the optional byte length of the <see cref="ColumnIndex"/>.</summary>
    public int? ColumnIndexLength { get; set; }
}

/// <summary>A Parquet row group containing column chunks for a horizontal slice of rows.</summary>
public sealed class RowGroup
{
    /// <summary>Gets or sets the column chunks in this row group.</summary>
    public List<ColumnChunk> Columns { get; set; } = new();
    /// <summary>Gets or sets the total byte size across all column chunks.</summary>
    public long TotalByteSize { get; set; }
    /// <summary>Gets or sets the number of rows in this row group.</summary>
    public long NumRows { get; set; }
    /// <summary>Gets or sets optional sort columns for this row group.</summary>
    public List<SortingColumn>? SortingColumns { get; set; }
    /// <summary>Gets or sets optional byte offset of the first column chunk in the file.</summary>
    public long? FileOffset { get; set; }
    /// <summary>Gets or sets optional total compressed size across all column chunks.</summary>
    public long? TotalCompressedSize { get; set; }
    /// <summary>Gets or sets optional zero-based row-group ordinal.</summary>
    public short? Ordinal { get; set; }
}

/// <summary>Top-level Parquet file footer metadata.</summary>
public sealed class FileMetaData
{
    /// <summary>Gets or sets the Parquet format version (typically 1 or 2).</summary>
    public int Version { get; set; } = 1;
    /// <summary>Gets or sets the flattened Parquet schema tree.</summary>
    public List<SchemaElement> Schema { get; set; } = new();
    /// <summary>Gets or sets the total row count across all row groups.</summary>
    public long NumRows { get; set; }
    /// <summary>Gets or sets the row groups in the file.</summary>
    public List<RowGroup> RowGroups { get; set; } = new();
    /// <summary>Gets or sets optional file-level key-value metadata.</summary>
    public List<ParquetKeyValue>? KeyValueMetadata { get; set; }
    /// <summary>Gets or sets the writer application identifier string.</summary>
    public string CreatedBy { get; set; } = "Glacier.Formats";
}

/// <summary>Parquet DataPage v1 header metadata.</summary>
public sealed class DataPageHeader
{
    /// <summary>Gets or sets the number of logical values (including nulls) in this page.</summary>
    public int NumValues { get; set; }
    /// <summary>Gets or sets the value encoding used by this page.</summary>
    public ParquetEncoding Encoding { get; set; }
    /// <summary>Gets or sets the encoding used for definition levels.</summary>
    public ParquetEncoding DefinitionLevelEncoding { get; set; }
    /// <summary>Gets or sets the encoding used for repetition levels.</summary>
    public ParquetEncoding RepetitionLevelEncoding { get; set; }
    /// <summary>Gets or sets optional page-level statistics.</summary>
    public ParquetStatistics? Statistics { get; set; }
}

/// <summary>Parquet DataPage v2 header metadata.</summary>
public sealed class DataPageHeaderV2
{
    /// <summary>Gets or sets the number of values (including nulls) in this page.</summary>
    public int NumValues { get; set; }
    /// <summary>Gets or sets the number of null values in this page.</summary>
    public int NumNulls { get; set; }
    /// <summary>Gets or sets the number of top-level rows in this page.</summary>
    public int NumRows { get; set; }
    /// <summary>Gets or sets the value encoding used by this page.</summary>
    public ParquetEncoding Encoding { get; set; }
    /// <summary>Gets or sets the uncompressed byte length of definition levels in the page payload.</summary>
    public int DefinitionLevelsByteLength { get; set; }
    /// <summary>Gets or sets the uncompressed byte length of repetition levels in the page payload.</summary>
    public int RepetitionLevelsByteLength { get; set; }
    /// <summary>Gets or sets whether the value payload slice is compressed with the column chunk codec (default <c>true</c>).</summary>
    public bool IsCompressed { get; set; } = true;
    /// <summary>Gets or sets optional page-level statistics.</summary>
    public ParquetStatistics? Statistics { get; set; }
}

/// <summary>Parquet DictionaryPage header metadata.</summary>
public sealed class DictionaryPageHeader
{
    /// <summary>Gets or sets the number of entries in the dictionary page.</summary>
    public int NumValues { get; set; }
    /// <summary>Gets or sets the encoding used by the dictionary page.</summary>
    public ParquetEncoding Encoding { get; set; }
    /// <summary>Gets or sets whether the dictionary entries are sorted.</summary>
    public bool? IsSorted { get; set; }
}

/// <summary>Header preceding every Parquet page in a column chunk.</summary>
public sealed class PageHeader
{
    /// <summary>Gets or sets the page type.</summary>
    public PageType Type { get; set; }
    /// <summary>Gets or sets the uncompressed page payload byte size (excluding header).</summary>
    public int UncompressedPageSize { get; set; }
    /// <summary>Gets or sets the compressed page payload byte size (excluding header).</summary>
    public int CompressedPageSize { get; set; }
    /// <summary>Gets or sets the optional CRC-32 checksum of the compressed page payload.</summary>
    public int? Crc { get; set; }
    /// <summary>Gets or sets the DataPage v1 header when <see cref="Type"/> is <see cref="PageType.DataPage"/>.</summary>
    public DataPageHeader? DataPageHeader { get; set; }
    /// <summary>Gets or sets the DictionaryPage header when <see cref="Type"/> is <see cref="PageType.DictionaryPage"/>.</summary>
    public DictionaryPageHeader? DictionaryPageHeader { get; set; }
    /// <summary>Gets or sets the DataPage v2 header when <see cref="Type"/> is <see cref="PageType.DataPageV2"/>.</summary>
    public DataPageHeaderV2? DataPageHeaderV2 { get; set; }
}

/// <summary>Per-page bounds and nullability metadata stored in a Parquet <c>ColumnIndex</c>.</summary>
public sealed class ColumnIndex
{
    /// <summary>Gets or sets flags indicating pages that contain only nulls.</summary>
    public List<bool> NullPages { get; set; } = new();
    /// <summary>Gets or sets PLAIN-encoded minimum values per page.</summary>
    public List<byte[]> MinValues { get; set; } = new();
    /// <summary>Gets or sets PLAIN-encoded maximum values per page.</summary>
    public List<byte[]> MaxValues { get; set; } = new();
    /// <summary>Gets or sets the ordering of page bounds.</summary>
    public BoundaryOrder BoundaryOrder { get; set; } = BoundaryOrder.Unordered;
    /// <summary>Gets or sets optional per-page null counts.</summary>
    public List<long>? NullCounts { get; set; }
}

/// <summary>Physical location and first row index of a data page within a column chunk.</summary>
public sealed class PageLocation
{
    /// <summary>Gets or sets the absolute file byte offset of the page header.</summary>
    public long Offset { get; set; }
    /// <summary>Gets or sets the compressed page size including header bytes.</summary>
    public int CompressedPageSize { get; set; }
    /// <summary>Gets or sets the zero-based row index within the row group for the first row on this page.</summary>
    public long FirstRowIndex { get; set; }
}

/// <summary>Page offset index stored per column chunk for targeted page reads.</summary>
public sealed class OffsetIndex
{
    /// <summary>Gets or sets the ordered page locations in this column chunk.</summary>
    public List<PageLocation> PageLocations { get; set; } = new();
}

/// <summary>Parquet Bloom filter algorithm identifier.</summary>
public enum BloomFilterAlgorithm
{
    /// <summary>256-bit Split Block Bloom Filter.</summary>
    SplitBlock = 0
}

/// <summary>Parquet Bloom filter hash identifier.</summary>
public enum BloomFilterHash
{
    /// <summary>64-bit xxHash (seed 0).</summary>
    XxHash = 0
}

/// <summary>Parquet Bloom filter compression identifier.</summary>
public enum BloomFilterCompression
{
    /// <summary>Uncompressed bitset.</summary>
    Uncompressed = 0
}

/// <summary>Thrift header preceding a Parquet Split Block Bloom Filter bitset.</summary>
public sealed class BloomFilterHeader
{
    /// <summary>Gets or sets the bitset byte length.</summary>
    public int NumBytes { get; set; }
    /// <summary>Gets or sets the Bloom filter algorithm.</summary>
    public BloomFilterAlgorithm Algorithm { get; set; } = BloomFilterAlgorithm.SplitBlock;
    /// <summary>Gets or sets the Bloom filter hash function.</summary>
    public BloomFilterHash Hash { get; set; } = BloomFilterHash.XxHash;
    /// <summary>Gets or sets the Bloom filter compression.</summary>
    public BloomFilterCompression Compression { get; set; } = BloomFilterCompression.Uncompressed;
}
