namespace Glacier.Formats.Arrow;

using System;
using System.Collections.Generic;

/// <summary>
/// Logical column data type identifiers for Glacier Compact Columnar IPC v1/v2 and Apache Arrow interchange.
/// </summary>
public enum ArrowTypeId : byte
{
    /// <summary>Null-only type.</summary>
    Null = 0,
    /// <summary>1-bit packed boolean.</summary>
    Boolean = 1,
    /// <summary>Signed 8-bit integer.</summary>
    Int8 = 2,
    /// <summary>Unsigned 8-bit integer.</summary>
    UInt8 = 3,
    /// <summary>Signed 16-bit integer.</summary>
    Int16 = 4,
    /// <summary>Unsigned 16-bit integer.</summary>
    UInt16 = 5,
    /// <summary>Signed 32-bit integer.</summary>
    Int32 = 6,
    /// <summary>Unsigned 32-bit integer.</summary>
    UInt32 = 7,
    /// <summary>Signed 64-bit integer.</summary>
    Int64 = 8,
    /// <summary>Unsigned 64-bit integer.</summary>
    UInt64 = 9,
    /// <summary>32-bit IEEE floating-point number.</summary>
    Float = 10,
    /// <summary>64-bit IEEE floating-point number.</summary>
    Double = 11,
    /// <summary>Variable-length UTF-8 encoded string (32-bit offsets).</summary>
    Utf8 = 12,
    /// <summary>Variable-length binary byte sequence (32-bit offsets).</summary>
    Binary = 13,
    /// <summary>32-bit days since UNIX epoch.</summary>
    Date32 = 14,
    /// <summary>64-bit milliseconds since UNIX epoch.</summary>
    Date64 = 15,
    /// <summary>64-bit timestamp.</summary>
    Timestamp = 16,
    /// <summary>64-bit elapsed duration.</summary>
    Duration = 17,
    /// <summary>128-bit decimal value.</summary>
    Decimal128 = 18,
    /// <summary>64-bit time of day.</summary>
    Time64 = 19,
    /// <summary>Nested composite struct of named child fields.</summary>
    Struct = 20,
    /// <summary>Nested variable-length list of child elements (32-bit offsets).</summary>
    List = 21,
    /// <summary>Nested key-value map (32-bit offsets over key/value struct entries).</summary>
    Map = 22,
    /// <summary>Fixed-size binary byte sequence.</summary>
    FixedSizeBinary = 23,
    /// <summary>16-bit IEEE 754 half-precision floating-point number.</summary>
    Float16 = 24,
    /// <summary>Variable-length UTF-8 encoded string (64-bit offsets).</summary>
    LargeUtf8 = 25,
    /// <summary>Variable-length binary byte sequence (64-bit offsets).</summary>
    LargeBinary = 26
}

/// <summary>
/// Represents a columnar data type backed by an <see cref="ArrowTypeId"/>.
/// </summary>
/// <param name="Id">The underlying <see cref="ArrowTypeId"/>.</param>
public readonly record struct ArrowType(ArrowTypeId Id)
{
    /// <summary>Null type.</summary>
    public static readonly ArrowType Null = new(ArrowTypeId.Null);
    /// <summary>Boolean type.</summary>
    public static readonly ArrowType Boolean = new(ArrowTypeId.Boolean);
    /// <summary>Signed 8-bit integer type.</summary>
    public static readonly ArrowType Int8 = new(ArrowTypeId.Int8);
    /// <summary>Unsigned 8-bit integer type.</summary>
    public static readonly ArrowType UInt8 = new(ArrowTypeId.UInt8);
    /// <summary>Signed 16-bit integer type.</summary>
    public static readonly ArrowType Int16 = new(ArrowTypeId.Int16);
    /// <summary>Unsigned 16-bit integer type.</summary>
    public static readonly ArrowType UInt16 = new(ArrowTypeId.UInt16);
    /// <summary>Signed 32-bit integer type.</summary>
    public static readonly ArrowType Int32 = new(ArrowTypeId.Int32);
    /// <summary>Unsigned 32-bit integer type.</summary>
    public static readonly ArrowType UInt32 = new(ArrowTypeId.UInt32);
    /// <summary>Signed 64-bit integer type.</summary>
    public static readonly ArrowType Int64 = new(ArrowTypeId.Int64);
    /// <summary>Unsigned 64-bit integer type.</summary>
    public static readonly ArrowType UInt64 = new(ArrowTypeId.UInt64);
    /// <summary>32-bit floating-point type.</summary>
    public static readonly ArrowType Float = new(ArrowTypeId.Float);
    /// <summary>64-bit floating-point type.</summary>
    public static readonly ArrowType Double = new(ArrowTypeId.Double);
    /// <summary>Variable-length UTF-8 string type.</summary>
    public static readonly ArrowType Utf8 = new(ArrowTypeId.Utf8);
    /// <summary>Variable-length binary type.</summary>
    public static readonly ArrowType Binary = new(ArrowTypeId.Binary);
    /// <summary>32-bit date type.</summary>
    public static readonly ArrowType Date32 = new(ArrowTypeId.Date32);
    /// <summary>64-bit date type.</summary>
    public static readonly ArrowType Date64 = new(ArrowTypeId.Date64);
    /// <summary>64-bit timestamp type.</summary>
    public static readonly ArrowType Timestamp = new(ArrowTypeId.Timestamp);
    /// <summary>64-bit duration type.</summary>
    public static readonly ArrowType Duration = new(ArrowTypeId.Duration);
    /// <summary>128-bit decimal type.</summary>
    public static readonly ArrowType Decimal128 = new(ArrowTypeId.Decimal128);
    /// <summary>64-bit time-of-day type.</summary>
    public static readonly ArrowType Time64 = new(ArrowTypeId.Time64);
    /// <summary>Nested struct type.</summary>
    public static readonly ArrowType Struct = new(ArrowTypeId.Struct);
    /// <summary>Nested list type.</summary>
    public static readonly ArrowType List = new(ArrowTypeId.List);
    /// <summary>Nested map type.</summary>
    public static readonly ArrowType Map = new(ArrowTypeId.Map);
    /// <summary>Fixed-size binary type (width specified on <see cref="ArrowField.FixedByteWidth"/>).</summary>
    public static readonly ArrowType FixedSizeBinary = new(ArrowTypeId.FixedSizeBinary);
    /// <summary>16-bit half-precision floating-point type.</summary>
    public static readonly ArrowType Float16 = new(ArrowTypeId.Float16);
    /// <summary>Large UTF-8 string type (64-bit offsets).</summary>
    public static readonly ArrowType LargeUtf8 = new(ArrowTypeId.LargeUtf8);
    /// <summary>Large binary type (64-bit offsets).</summary>
    public static readonly ArrowType LargeBinary = new(ArrowTypeId.LargeBinary);

    /// <summary>
    /// Gets the fixed element byte width for fixed-size types, or <c>0</c> for variable-length/nested/null types.
    /// </summary>
    public int ByteWidth => Id switch
    {
        ArrowTypeId.Boolean or ArrowTypeId.Int8 or ArrowTypeId.UInt8 => 1,
        ArrowTypeId.Int16 or ArrowTypeId.UInt16 or ArrowTypeId.Float16 => 2,
        ArrowTypeId.Int32 or ArrowTypeId.UInt32 or ArrowTypeId.Float or ArrowTypeId.Date32 => 4,
        ArrowTypeId.Int64 or ArrowTypeId.UInt64 or ArrowTypeId.Double or ArrowTypeId.Date64 or ArrowTypeId.Timestamp or ArrowTypeId.Duration or ArrowTypeId.Time64 => 8,
        ArrowTypeId.Decimal128 => 16,
        _ => 0
    };
}

/// <summary>
/// Describes a named column field in an <see cref="ArrowSchema"/>, including optional nested children and type parameters.
/// </summary>
public sealed class ArrowField
{
    private static readonly IReadOnlyDictionary<string, string> s_emptyMetadata = new Dictionary<string, string>(0);

    /// <summary>Gets the column name.</summary>
    public string Name { get; }
    /// <summary>Gets the column data type.</summary>
    public ArrowType DataType { get; }
    /// <summary>Gets whether the column may contain null values.</summary>
    public bool IsNullable { get; }
    /// <summary>Gets the ordered child fields for nested types (<see cref="ArrowTypeId.Struct"/>, <see cref="ArrowTypeId.List"/>, <see cref="ArrowTypeId.Map"/>).</summary>
    public IReadOnlyList<ArrowField> Children { get; }
    /// <summary>Gets the fixed byte width for <see cref="ArrowTypeId.FixedSizeBinary"/> (0 otherwise).</summary>
    public int FixedByteWidth { get; }
    /// <summary>Gets the decimal precision for <see cref="ArrowTypeId.Decimal128"/> (38 default).</summary>
    public int DecimalPrecision { get; }
    /// <summary>Gets the decimal scale for <see cref="ArrowTypeId.Decimal128"/> (0 default).</summary>
    public int DecimalScale { get; }
    /// <summary>Gets optional key-value field metadata.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>
    /// Initializes a new <see cref="ArrowField"/>.
    /// </summary>
    /// <param name="name">The column name.</param>
    /// <param name="dataType">The column data type.</param>
    /// <param name="isNullable">Whether null values are allowed.</param>
    public ArrowField(string name, ArrowType dataType, bool isNullable = true)
        : this(name, dataType, isNullable, null, 0, 0, 0, null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="ArrowField"/> with optional child fields and type parameters.
    /// </summary>
    public ArrowField(
        string name,
        ArrowType dataType,
        bool isNullable,
        IReadOnlyList<ArrowField>? children,
        int fixedByteWidth = 0,
        int decimalPrecision = 0,
        int decimalScale = 0,
        IDictionary<string, string>? metadata = null)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        DataType = dataType;
        IsNullable = isNullable;
        Children = children is { Count: > 0 } ? new List<ArrowField>(children) : [];
        FixedByteWidth = fixedByteWidth;
        DecimalPrecision = decimalPrecision;
        DecimalScale = decimalScale;
        Metadata = metadata is { Count: > 0 } ? new Dictionary<string, string>(metadata) : s_emptyMetadata;
    }

    /// <summary>Creates a nested <see cref="ArrowTypeId.Struct"/> field.</summary>
    public static ArrowField Struct(string name, IReadOnlyList<ArrowField> children, bool isNullable = true)
        => new(name, ArrowType.Struct, isNullable, children);

    /// <summary>Creates a nested <see cref="ArrowTypeId.List"/> field with an element child field.</summary>
    public static ArrowField List(string name, ArrowField elementField, bool isNullable = true)
    {
        ArgumentNullException.ThrowIfNull(elementField);
        return new(name, ArrowType.List, isNullable, [elementField]);
    }

    /// <summary>Creates a nested <see cref="ArrowTypeId.Map"/> field with a key-value <c>entries</c> struct child.</summary>
    public static ArrowField Map(string name, ArrowField keyField, ArrowField valueField, bool isNullable = true)
    {
        ArgumentNullException.ThrowIfNull(keyField);
        ArgumentNullException.ThrowIfNull(valueField);
        var entries = new ArrowField("entries", ArrowType.Struct, isNullable: false, [keyField, valueField]);
        return new(name, ArrowType.Map, isNullable, [entries]);
    }

    /// <summary>Creates a <see cref="ArrowTypeId.FixedSizeBinary"/> field with explicit byte width.</summary>
    public static ArrowField FixedSizeBinary(string name, int byteWidth, bool isNullable = true)
    {
        if (byteWidth <= 0) throw new ArgumentOutOfRangeException(nameof(byteWidth));
        return new(name, ArrowType.FixedSizeBinary, isNullable, null, fixedByteWidth: byteWidth);
    }

    /// <summary>Creates a <see cref="ArrowTypeId.Decimal128"/> field with precision and scale.</summary>
    public static ArrowField Decimal(string name, int precision, int scale, bool isNullable = true)
        => new(name, ArrowType.Decimal128, isNullable, null, decimalPrecision: precision, decimalScale: scale);

    internal int EffectiveByteWidth => DataType.Id == ArrowTypeId.FixedSizeBinary ? FixedByteWidth : DataType.ByteWidth;

    /// <inheritdoc />
    public override string ToString() => $"{Name}: {DataType.Id}{(IsNullable ? "?" : "")}";
}

/// <summary>
/// Ordered collection of <see cref="ArrowField"/> definitions and optional metadata.
/// </summary>
public sealed class ArrowSchema
{
    /// <summary>Gets the ordered fields in this schema.</summary>
    public IReadOnlyList<ArrowField> Fields { get; }
    /// <summary>Gets optional key-value schema metadata.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>
    /// Initializes a new <see cref="ArrowSchema"/>.
    /// </summary>
    /// <param name="fields">The ordered fields.</param>
    /// <param name="metadata">Optional schema metadata dictionary.</param>
    public ArrowSchema(IEnumerable<ArrowField> fields, IDictionary<string, string>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Fields = new List<ArrowField>(fields);
        Metadata = metadata != null ? new Dictionary<string, string>(metadata) : new Dictionary<string, string>();
    }

    /// <summary>Gets the number of fields in this schema.</summary>
    public int FieldCount => Fields.Count;

    /// <summary>Gets the field at <paramref name="index"/>.</summary>
    public ArrowField GetField(int index) => Fields[index];

    /// <summary>Gets the field at <paramref name="index"/>.</summary>
    public ArrowField GetFieldByIndex(int index) => Fields[index];

    /// <summary>
    /// Finds the zero-based index of the field matching <paramref name="name"/> (case-insensitive), or <c>-1</c>.
    /// </summary>
    public int GetFieldIndex(string name)
    {
        for (int i = 0; i < Fields.Count; i++)
        {
            if (string.Equals(Fields[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }
}

/// <summary>
/// Represents a byte-offset and byte-length slice within a record batch body buffer.
/// </summary>
/// <param name="Offset">The starting byte offset.</param>
/// <param name="Length">The byte length.</param>
public readonly record struct ArrowBuffer(long Offset, long Length);

/// <summary>
/// Represents the logical element count and null count of a column node.
/// </summary>
/// <param name="Length">The total number of elements.</param>
/// <param name="NullCount">The number of null elements.</param>
public readonly record struct ArrowFieldNode(long Length, long NullCount);

/// <summary>
/// Message type tags for Glacier Compact Columnar IPC v1/v2 frames.
/// </summary>
public enum ArrowMessageType : byte
{
    /// <summary>No message / end-of-stream marker.</summary>
    None = 0,
    /// <summary>Schema definition message.</summary>
    Schema = 1,
    /// <summary>Dictionary batch message.</summary>
    DictionaryBatch = 2,
    /// <summary>Columnar record batch message.</summary>
    RecordBatch = 3
}
