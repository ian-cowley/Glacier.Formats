namespace Glacier.Formats.Parquet;

using System;
using System.Collections.Generic;
using Glacier.Formats.Arrow;

/// <summary>Parquet data page format version.</summary>
public enum ParquetPageVersion
{
    /// <summary>Parquet DataPage v1 (<c>PageType.DataPage</c>).</summary>
    V1 = 1,
    /// <summary>Parquet DataPage v2 (<c>PageType.DataPageV2</c>) with uncompressed levels.</summary>
    V2 = 2
}

/// <summary>Column value encoding selection policy for <see cref="ParquetWriter"/>.</summary>
public enum ParquetColumnEncodingStrategy
{
    /// <summary>Automatically picks <c>RLE_DICTIONARY</c> when beneficial, falling back to <c>PLAIN</c>.</summary>
    Auto = 0,
    /// <summary>Always uses <c>PLAIN</c> encoding.</summary>
    Plain = 1,
    /// <summary>Uses <c>RLE_DICTIONARY</c> when cardinality permits, falling back to <c>PLAIN</c>.</summary>
    Dictionary = 2,
    /// <summary>Uses <c>DELTA_BINARY_PACKED</c> for <c>INT32</c>/<c>INT64</c> columns.</summary>
    DeltaBinaryPacked = 3,
    /// <summary>Uses <c>DELTA_BYTE_ARRAY</c> for <c>BYTE_ARRAY</c>/<c>FIXED_LEN_BYTE_ARRAY</c> columns.</summary>
    DeltaByteArray = 4,
    /// <summary>Uses <c>BYTE_STREAM_SPLIT</c> for floating-point and fixed-width numeric columns.</summary>
    ByteStreamSplit = 5,
    /// <summary>Uses <c>DELTA_LENGTH_BYTE_ARRAY</c> for <c>BYTE_ARRAY</c> columns.</summary>
    DeltaLengthByteArray = 6
}

/// <summary>Configuration options for <see cref="ParquetWriter"/>.</summary>
public sealed class ParquetWriteOptions
{
    /// <summary>Gets or sets the page compression codec (default <see cref="CompressionCodec.Snappy"/>).</summary>
    public CompressionCodec Codec { get; set; } = CompressionCodec.Snappy;
    /// <summary>Gets or sets the data page format version (default <see cref="ParquetPageVersion.V1"/>).</summary>
    public ParquetPageVersion PageVersion { get; set; } = ParquetPageVersion.V1;
    /// <summary>Gets or sets the default column encoding strategy (default <see cref="ParquetColumnEncodingStrategy.Plain"/>).</summary>
    public ParquetColumnEncodingStrategy Encoding { get; set; } = ParquetColumnEncodingStrategy.Plain;
    /// <summary>Gets or sets optional per-column encoding overrides keyed by column name.</summary>
    public IDictionary<string, ParquetColumnEncodingStrategy>? ColumnEncodings { get; set; }
    /// <summary>Gets or sets the maximum rows per data page (<c>0</c> writes one page per column chunk).</summary>
    public int MaxPageRows { get; set; }
    /// <summary>Gets or sets the row-group row count when splitting a large batch (<c>0</c> preserves batch boundaries).</summary>
    public int RowGroupSize { get; set; }
    /// <summary>Gets or sets whether column and page min/max/null statistics are written (default <c>true</c>).</summary>
    public bool WriteStatistics { get; set; } = true;
    /// <summary>Gets or sets whether <see cref="ColumnIndex"/> and <see cref="OffsetIndex"/> are written (default <c>true</c>).</summary>
    public bool WritePageIndex { get; set; } = true;
    /// <summary>Gets or sets whether Split Block Bloom Filters are written per column chunk (default <c>false</c>).</summary>
    public bool WriteBloomFilters { get; set; }
    /// <summary>Gets or sets the target Bloom filter false positive probability (default <c>0.01</c>).</summary>
    public double BloomFilterFpp { get; set; } = 0.01;
    /// <summary>Gets or sets the Zstandard compression level when <see cref="Codec"/> is <see cref="CompressionCodec.Zstd"/> (default <c>3</c>).</summary>
    public int ZstdCompressionLevel { get; set; } = 3;
    /// <summary>Gets or sets the <c>CreatedBy</c> footer string (default <c>"Glacier.Formats 2.0"</c>).</summary>
    public string CreatedBy { get; set; } = "Glacier.Formats 2.0";
}

/// <summary>Configuration options for <see cref="ParquetReader"/> supporting column projection and predicate pushdown.</summary>
public sealed class ParquetReadOptions
{
    /// <summary>Gets or sets the optional subset of top-level column names to read (<c>null</c> reads all columns).</summary>
    public IReadOnlyList<string>? Columns { get; set; }
    /// <summary>Gets or sets an optional predicate used for row-group, page-index, and Bloom-filter pruning.</summary>
    public ParquetPredicate? Predicate { get; set; }
    /// <summary>Gets or sets whether <see cref="ColumnIndex"/> / <see cref="OffsetIndex"/> page pruning is enabled when available (default <c>true</c>).</summary>
    public bool UsePageIndex { get; set; } = true;
    /// <summary>Gets or sets whether Split Block Bloom Filters are consulted during equality pruning (default <c>true</c>).</summary>
    public bool UseBloomFilters { get; set; } = true;
}

/// <summary>Inspectable metadata summary returned by <see cref="ParquetReader.InspectMetadata(System.IO.Stream)"/>.</summary>
public sealed class ParquetFileMetadataInfo
{
    internal ParquetFileMetadataInfo(FileMetaData fileMetaData, ArrowSchema schema, int totalRowGroups)
    {
        FileMetaData = fileMetaData;
        Schema = schema;
        RowGroupCount = totalRowGroups;
        TotalRows = fileMetaData.NumRows;
    }

    /// <summary>Gets the raw Parquet <see cref="Parquet.FileMetaData"/>.</summary>
    public FileMetaData FileMetaData { get; }
    /// <summary>Gets the mapped <see cref="ArrowSchema"/>.</summary>
    public ArrowSchema Schema { get; }
    /// <summary>Gets the number of row groups in the file.</summary>
    public int RowGroupCount { get; }
    /// <summary>Gets the total number of rows across all row groups.</summary>
    public long TotalRows { get; }
}
