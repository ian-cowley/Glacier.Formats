namespace Glacier.Formats.Parquet;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// Typed scalar literal used in <see cref="ParquetPredicate"/> pushdown expressions.
/// </summary>
public readonly struct ParquetValue : IComparable<ParquetValue>, IEquatable<ParquetValue>
{
    /// <summary>Kind of scalar stored in this <see cref="ParquetValue"/>.</summary>
    public enum ValueKind : byte
    {
        /// <summary>32-bit signed integer.</summary>
        Int32 = 1,
        /// <summary>64-bit signed integer.</summary>
        Int64 = 2,
        /// <summary>32-bit IEEE float.</summary>
        Float = 3,
        /// <summary>64-bit IEEE double.</summary>
        Double = 4,
        /// <summary>Boolean.</summary>
        Boolean = 5,
        /// <summary>UTF-8 / Binary byte sequence.</summary>
        Bytes = 6
    }

    private readonly long _bits;
    private readonly byte[]? _bytes;

    /// <summary>Gets the value kind.</summary>
    public ValueKind Kind { get; }

    private ParquetValue(ValueKind kind, long bits, byte[]? bytes = null)
    {
        Kind = kind;
        _bits = bits;
        _bytes = bytes;
    }

    /// <summary>Creates an Int32 value.</summary>
    public static ParquetValue FromInt32(int v) => new(ValueKind.Int32, v);
    /// <summary>Creates an Int64 value.</summary>
    public static ParquetValue FromInt64(long v) => new(ValueKind.Int64, v);
    /// <summary>Creates a Float value.</summary>
    public static ParquetValue FromFloat(float v) => new(ValueKind.Float, BitConverter.SingleToInt32Bits(v));
    /// <summary>Creates a Double value.</summary>
    public static ParquetValue FromDouble(double v) => new(ValueKind.Double, BitConverter.DoubleToInt64Bits(v));
    /// <summary>Creates a Boolean value.</summary>
    public static ParquetValue FromBoolean(bool v) => new(ValueKind.Boolean, v ? 1L : 0L);
    /// <summary>Creates a UTF-8 string value.</summary>
    public static ParquetValue FromString(string s) => new(ValueKind.Bytes, 0, Encoding.UTF8.GetBytes(s ?? throw new ArgumentNullException(nameof(s))));
    /// <summary>Creates a raw byte array value.</summary>
    public static ParquetValue FromBytes(ReadOnlySpan<byte> bytes) => new(ValueKind.Bytes, 0, bytes.ToArray());

    internal int AsInt32() => unchecked((int)_bits);
    internal long AsInt64() => _bits;
    internal float AsFloat() => BitConverter.Int32BitsToSingle(unchecked((int)_bits));
    internal double AsDouble() => BitConverter.Int64BitsToDouble(_bits);
    internal bool AsBoolean() => _bits != 0;
    internal ReadOnlySpan<byte> AsBytes() => _bytes ?? ReadOnlySpan<byte>.Empty;

    /// <summary>Encodes this value in canonical Parquet PLAIN little-endian representation.</summary>
    internal byte[] ToPlainBytes()
    {
        switch (Kind)
        {
            case ValueKind.Int32:
            {
                byte[] b = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(b, AsInt32());
                return b;
            }
            case ValueKind.Int64:
            {
                byte[] b = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(b, AsInt64());
                return b;
            }
            case ValueKind.Float:
            {
                byte[] b = new byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(b, AsFloat());
                return b;
            }
            case ValueKind.Double:
            {
                byte[] b = new byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(b, AsDouble());
                return b;
            }
            case ValueKind.Boolean:
                return [(byte)(AsBoolean() ? 1 : 0)];
            case ValueKind.Bytes:
                return _bytes ?? [];
            default:
                return [];
        }
    }

    internal static bool TryDecodeStatBound(ReadOnlySpan<byte> raw, ParquetType physicalType, out ParquetValue value)
    {
        value = default;
        switch (physicalType)
        {
            case ParquetType.Int32 when raw.Length >= 4:
                value = FromInt32(BinaryPrimitives.ReadInt32LittleEndian(raw));
                return true;
            case ParquetType.Int64 when raw.Length >= 8:
                value = FromInt64(BinaryPrimitives.ReadInt64LittleEndian(raw));
                return true;
            case ParquetType.Float when raw.Length >= 4:
                value = FromFloat(BinaryPrimitives.ReadSingleLittleEndian(raw));
                return true;
            case ParquetType.Double when raw.Length >= 8:
                value = FromDouble(BinaryPrimitives.ReadDoubleLittleEndian(raw));
                return true;
            case ParquetType.Boolean when raw.Length >= 1:
                value = FromBoolean(raw[0] != 0);
                return true;
            case ParquetType.ByteArray:
            case ParquetType.FixedLenByteArray:
                value = FromBytes(raw);
                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc />
    public int CompareTo(ParquetValue other)
    {
        if (Kind != other.Kind)
        {
            // Numeric widening comparison if Int32 vs Int64 or Float vs Double
            if (Kind is ValueKind.Int32 or ValueKind.Int64 && other.Kind is ValueKind.Int32 or ValueKind.Int64)
            {
                long a = Kind == ValueKind.Int32 ? AsInt32() : AsInt64();
                long b = other.Kind == ValueKind.Int32 ? other.AsInt32() : other.AsInt64();
                return a.CompareTo(b);
            }
            if (Kind is ValueKind.Float or ValueKind.Double && other.Kind is ValueKind.Float or ValueKind.Double)
            {
                double a = Kind == ValueKind.Float ? AsFloat() : AsDouble();
                double b = other.Kind == ValueKind.Float ? other.AsFloat() : other.AsDouble();
                return a.CompareTo(b);
            }
            return ((int)Kind).CompareTo((int)other.Kind);
        }

        return Kind switch
        {
            ValueKind.Int32 => AsInt32().CompareTo(other.AsInt32()),
            ValueKind.Int64 => AsInt64().CompareTo(other.AsInt64()),
            ValueKind.Float => AsFloat().CompareTo(other.AsFloat()),
            ValueKind.Double => AsDouble().CompareTo(other.AsDouble()),
            ValueKind.Boolean => AsBoolean().CompareTo(other.AsBoolean()),
            ValueKind.Bytes => AsBytes().SequenceCompareTo(other.AsBytes()),
            _ => 0
        };
    }

    /// <inheritdoc />
    public bool Equals(ParquetValue other) => CompareTo(other) == 0;
    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ParquetValue other && Equals(other);
    /// <inheritdoc />
    public override int GetHashCode() => Kind == ValueKind.Bytes
        ? HashCode.Combine(Kind, _bytes?.Length ?? 0)
        : HashCode.Combine(Kind, _bits);
}

/// <summary>
/// Composable predicate AST for row-group min/max statistics, <see cref="ColumnIndex"/> page pruning,
/// and <see cref="ParquetBloomFilter"/> pushdown in <see cref="ParquetReader"/>.
/// </summary>
public abstract class ParquetPredicate
{
    /// <summary>Matches rows where <paramref name="columnName"/> equals <paramref name="value"/>.</summary>
    public static ParquetPredicate Eq(string columnName, ParquetValue value) => new ComparisonPredicate(columnName, ComparisonOp.Eq, value);
    /// <summary>Matches rows where <paramref name="columnName"/> does not equal <paramref name="value"/>.</summary>
    public static ParquetPredicate Neq(string columnName, ParquetValue value) => new ComparisonPredicate(columnName, ComparisonOp.Neq, value);
    /// <summary>Matches rows where <paramref name="columnName"/> &gt; <paramref name="value"/>.</summary>
    public static ParquetPredicate Gt(string columnName, ParquetValue value) => new ComparisonPredicate(columnName, ComparisonOp.Gt, value);
    /// <summary>Matches rows where <paramref name="columnName"/> &gt;= <paramref name="value"/>.</summary>
    public static ParquetPredicate Gte(string columnName, ParquetValue value) => new ComparisonPredicate(columnName, ComparisonOp.Gte, value);
    /// <summary>Matches rows where <paramref name="columnName"/> &lt; <paramref name="value"/>.</summary>
    public static ParquetPredicate Lt(string columnName, ParquetValue value) => new ComparisonPredicate(columnName, ComparisonOp.Lt, value);
    /// <summary>Matches rows where <paramref name="columnName"/> &lt;= <paramref name="value"/>.</summary>
    public static ParquetPredicate Lte(string columnName, ParquetValue value) => new ComparisonPredicate(columnName, ComparisonOp.Lte, value);
    /// <summary>Matches rows where <paramref name="columnName"/> is in [<paramref name="minInclusive"/>, <paramref name="maxInclusive"/>].</summary>
    public static ParquetPredicate Between(string columnName, ParquetValue minInclusive, ParquetValue maxInclusive)
        => And(Gte(columnName, minInclusive), Lte(columnName, maxInclusive));
    /// <summary>Matches rows where <paramref name="columnName"/> matches any value in <paramref name="values"/>.</summary>
    public static ParquetPredicate In(string columnName, IReadOnlyList<ParquetValue> values) => new InPredicate(columnName, values);
    /// <summary>Logical conjunction of two predicates.</summary>
    public static ParquetPredicate And(ParquetPredicate left, ParquetPredicate right) => new LogicalPredicate(left, right, isAnd: true);
    /// <summary>Logical disjunction of two predicates.</summary>
    public static ParquetPredicate Or(ParquetPredicate left, ParquetPredicate right) => new LogicalPredicate(left, right, isAnd: false);

    internal abstract bool MayMatchStats(
        Func<string, (ParquetType Type, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver);

    internal abstract bool MayMatchPage(
        string columnName,
        ParquetType physicalType,
        ReadOnlySpan<byte> minBytes,
        ReadOnlySpan<byte> maxBytes,
        bool isNullPage);

    internal abstract void CollectReferencedColumns(HashSet<string> columns);

    private enum ComparisonOp { Eq, Neq, Gt, Gte, Lt, Lte }

    private sealed class ComparisonPredicate : ParquetPredicate
    {
        private readonly string _column;
        private readonly ComparisonOp _op;
        private readonly ParquetValue _value;

        public ComparisonPredicate(string column, ComparisonOp op, ParquetValue value)
        {
            _column = column ?? throw new ArgumentNullException(nameof(column));
            _op = op;
            _value = value;
        }

        internal override void CollectReferencedColumns(HashSet<string> columns) => columns.Add(_column);

        internal override bool MayMatchStats(Func<string, (ParquetType Type, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        {
            var entry = resolver(_column);
            if (!entry.HasValue) return true;
            var (pType, stats, bloom) = entry.Value;

            if (_op == ComparisonOp.Eq && bloom != null)
            {
                byte[] plain = _value.ToPlainBytes();
                if (!bloom.MightContain(plain))
                {
                    return false;
                }
            }

            if (stats == null) return true;
            byte[]? minRaw = stats.MinValue ?? stats.Min;
            byte[]? maxRaw = stats.MaxValue ?? stats.Max;
            if (minRaw == null || maxRaw == null) return true;

            return MayMatchBounds(pType, minRaw, maxRaw);
        }

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
        {
            if (!string.Equals(_column, columnName, StringComparison.OrdinalIgnoreCase)) return true;
            if (isNullPage) return false;
            if (minBytes.IsEmpty && maxBytes.IsEmpty) return true;
            return MayMatchBounds(physicalType, minBytes, maxBytes);
        }

        private bool MayMatchBounds(ParquetType pType, ReadOnlySpan<byte> minRaw, ReadOnlySpan<byte> maxRaw)
        {
            if (!ParquetValue.TryDecodeStatBound(minRaw, pType, out var minVal) ||
                !ParquetValue.TryDecodeStatBound(maxRaw, pType, out var maxVal))
            {
                return true;
            }

            return _op switch
            {
                ComparisonOp.Eq => _value.CompareTo(minVal) >= 0 && _value.CompareTo(maxVal) <= 0,
                ComparisonOp.Neq => !(_value.CompareTo(minVal) == 0 && _value.CompareTo(maxVal) == 0),
                ComparisonOp.Gt => maxVal.CompareTo(_value) > 0,
                ComparisonOp.Gte => maxVal.CompareTo(_value) >= 0,
                ComparisonOp.Lt => minVal.CompareTo(_value) < 0,
                ComparisonOp.Lte => minVal.CompareTo(_value) <= 0,
                _ => true
            };
        }
    }

    private sealed class InPredicate : ParquetPredicate
    {
        private readonly string _column;
        private readonly IReadOnlyList<ParquetValue> _values;

        public InPredicate(string column, IReadOnlyList<ParquetValue> values)
        {
            _column = column ?? throw new ArgumentNullException(nameof(column));
            _values = values ?? throw new ArgumentNullException(nameof(values));
        }

        internal override void CollectReferencedColumns(HashSet<string> columns) => columns.Add(_column);

        internal override bool MayMatchStats(Func<string, (ParquetType Type, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        {
            var entry = resolver(_column);
            if (!entry.HasValue) return true;
            var (pType, stats, bloom) = entry.Value;

            if (_values.Count == 0) return false;

            for (int i = 0; i < _values.Count; i++)
            {
                var v = _values[i];
                bool bloomOk = bloom == null || bloom.MightContain(v.ToPlainBytes());
                if (!bloomOk) continue;

                if (stats == null) return true;
                byte[]? minRaw = stats.MinValue ?? stats.Min;
                byte[]? maxRaw = stats.MaxValue ?? stats.Max;
                if (minRaw == null || maxRaw == null) return true;

                if (!ParquetValue.TryDecodeStatBound(minRaw, pType, out var minVal) ||
                    !ParquetValue.TryDecodeStatBound(maxRaw, pType, out var maxVal))
                {
                    return true;
                }

                if (v.CompareTo(minVal) >= 0 && v.CompareTo(maxVal) <= 0)
                {
                    return true;
                }
            }

            return false;
        }

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
        {
            if (!string.Equals(_column, columnName, StringComparison.OrdinalIgnoreCase)) return true;
            if (isNullPage || _values.Count == 0) return false;
            if (!ParquetValue.TryDecodeStatBound(minBytes, physicalType, out var minVal) ||
                !ParquetValue.TryDecodeStatBound(maxBytes, physicalType, out var maxVal))
            {
                return true;
            }

            for (int i = 0; i < _values.Count; i++)
            {
                var v = _values[i];
                if (v.CompareTo(minVal) >= 0 && v.CompareTo(maxVal) <= 0)
                {
                    return true;
                }
            }
            return false;
        }
    }

    private sealed class LogicalPredicate : ParquetPredicate
    {
        private readonly ParquetPredicate _left;
        private readonly ParquetPredicate _right;
        private readonly bool _isAnd;

        public LogicalPredicate(ParquetPredicate left, ParquetPredicate right, bool isAnd)
        {
            _left = left ?? throw new ArgumentNullException(nameof(left));
            _right = right ?? throw new ArgumentNullException(nameof(right));
            _isAnd = isAnd;
        }

        internal override void CollectReferencedColumns(HashSet<string> columns)
        {
            _left.CollectReferencedColumns(columns);
            _right.CollectReferencedColumns(columns);
        }

        internal override bool MayMatchStats(Func<string, (ParquetType Type, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        {
            return _isAnd
                ? _left.MayMatchStats(resolver) && _right.MayMatchStats(resolver)
                : _left.MayMatchStats(resolver) || _right.MayMatchStats(resolver);
        }

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
        {
            return _isAnd
                ? _left.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage) && _right.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage)
                : _left.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage) || _right.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage);
        }
    }
}
