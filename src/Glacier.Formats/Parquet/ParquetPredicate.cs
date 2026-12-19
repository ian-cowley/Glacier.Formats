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

    internal bool IsNaN => Kind switch
    {
        ValueKind.Float => float.IsNaN(AsFloat()),
        ValueKind.Double => double.IsNaN(AsDouble()),
        _ => false
    };

    /// <summary>Encodes this value in canonical Parquet PLAIN little-endian representation matching <paramref name="physicalType"/> when possible.</summary>
    internal bool TryToPlainBytesForType(ParquetType physicalType, out byte[] bytes)
    {
        switch (physicalType)
        {
            case ParquetType.Int32 when Kind == ValueKind.Int32:
                bytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(bytes, AsInt32());
                return true;
            case ParquetType.Int32 when Kind == ValueKind.Int64:
            {
                long v = AsInt64();
                if (v < int.MinValue || v > int.MaxValue) { bytes = []; return false; }
                bytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)v);
                return true;
            }
            case ParquetType.Int64 when Kind == ValueKind.Int64:
                bytes = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(bytes, AsInt64());
                return true;
            case ParquetType.Int64 when Kind == ValueKind.Int32:
                bytes = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(bytes, AsInt32());
                return true;
            case ParquetType.Float when Kind == ValueKind.Float:
                bytes = new byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(bytes, AsFloat());
                return true;
            case ParquetType.Float when Kind == ValueKind.Double:
            {
                float f = (float)AsDouble();
                if ((double)f != AsDouble()) { bytes = []; return false; }
                bytes = new byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(bytes, f);
                return true;
            }
            case ParquetType.Double when Kind == ValueKind.Double:
                bytes = new byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(bytes, AsDouble());
                return true;
            case ParquetType.Double when Kind == ValueKind.Float:
                bytes = new byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(bytes, AsFloat());
                return true;
            case ParquetType.Boolean when Kind == ValueKind.Boolean:
                bytes = [(byte)(AsBoolean() ? 1 : 0)];
                return true;
            case ParquetType.ByteArray when Kind == ValueKind.Bytes:
            case ParquetType.FixedLenByteArray when Kind == ValueKind.Bytes:
                bytes = _bytes ?? [];
                return true;
            default:
                bytes = [];
                return false;
        }
    }

    internal static bool TryDecodeStatBound(ReadOnlySpan<byte> raw, ParquetType physicalType, out ParquetValue value)
        => TryDecodeStatBound(raw, physicalType, isUnsigned: false, out value);

    internal static bool TryDecodeStatBound(ReadOnlySpan<byte> raw, ParquetType physicalType, bool isUnsigned, out ParquetValue value)
    {
        value = default;
        switch (physicalType)
        {
            case ParquetType.Int32 when raw.Length >= 4:
                value = isUnsigned
                    ? FromInt64(BinaryPrimitives.ReadUInt32LittleEndian(raw))
                    : FromInt32(BinaryPrimitives.ReadInt32LittleEndian(raw));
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

    internal bool IsZeroFloatOrDouble => Kind switch
    {
        ValueKind.Float => AsFloat() == 0f,
        ValueKind.Double => AsDouble() == 0.0,
        _ => false
    };

    internal int CompareTo(ParquetValue other, bool isUnsigned)
    {
        if (isUnsigned && Kind is ValueKind.Int32 or ValueKind.Int64 && other.Kind is ValueKind.Int32 or ValueKind.Int64)
        {
            long aSigned = Kind == ValueKind.Int32 ? AsInt32() : AsInt64();
            long bSigned = other.Kind == ValueKind.Int32 ? other.AsInt32() : other.AsInt64();
            // When one side is a negative Int32 literal compared against a UInt64 column, it is strictly smaller.
            if (Kind == ValueKind.Int32 && aSigned < 0) return -1;
            if (other.Kind == ValueKind.Int32 && bSigned < 0) return 1;
            return unchecked((ulong)aSigned).CompareTo(unchecked((ulong)bSigned));
        }
        return CompareTo(other);
    }

    private static int CompareTotalFloat(float a, float b)
    {
        if (a == 0f && b == 0f)
        {
            return float.IsNegative(a) == float.IsNegative(b) ? 0 : (float.IsNegative(a) ? -1 : 1);
        }
        return a.CompareTo(b);
    }

    private static int CompareTotalDouble(double a, double b)
    {
        if (a == 0.0 && b == 0.0)
        {
            return double.IsNegative(a) == double.IsNegative(b) ? 0 : (double.IsNegative(a) ? -1 : 1);
        }
        return a.CompareTo(b);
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
                return CompareTotalDouble(a, b);
            }
            return ((int)Kind).CompareTo((int)other.Kind);
        }

        return Kind switch
        {
            ValueKind.Int32 => AsInt32().CompareTo(other.AsInt32()),
            ValueKind.Int64 => AsInt64().CompareTo(other.AsInt64()),
            ValueKind.Float => CompareTotalFloat(AsFloat(), other.AsFloat()),
            ValueKind.Double => CompareTotalDouble(AsDouble(), other.AsDouble()),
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

    internal virtual bool MayMatchStats(
        Func<string, (ParquetType Type, bool IsUnsigned, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        => MayMatchStats(name =>
        {
            var e = resolver(name);
            return e.HasValue ? (e.Value.Type, e.Value.Stats, e.Value.Bloom) : null;
        });

    internal abstract bool MayMatchStats(
        Func<string, (ParquetType Type, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver);

    internal virtual bool MayMatchPage(
        string columnName,
        ParquetType physicalType,
        bool isUnsigned,
        ReadOnlySpan<byte> minBytes,
        ReadOnlySpan<byte> maxBytes,
        bool isNullPage)
        => MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage);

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
            => MayMatchStats(name =>
            {
                var e = resolver(name);
                return e.HasValue ? (e.Value.Type, false, e.Value.Stats, e.Value.Bloom) : null;
            });

        internal override bool MayMatchStats(Func<string, (ParquetType Type, bool IsUnsigned, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        {
            var entry = resolver(_column);
            if (!entry.HasValue) return true;
            var (pType, isUnsigned, stats, bloom) = entry.Value;

            if (_op == ComparisonOp.Eq && bloom != null && !_value.IsNaN && !_value.IsZeroFloatOrDouble && _value.TryToPlainBytesForType(pType, out byte[] plain))
            {
                if (!bloom.MightContain(plain))
                {
                    return false;
                }
            }

            if (stats == null) return true;
            byte[]? minRaw = stats.MinValue ?? stats.Min;
            byte[]? maxRaw = stats.MaxValue ?? stats.Max;
            if (minRaw == null || maxRaw == null) return true;

            return MayMatchBounds(pType, isUnsigned, minRaw, maxRaw);
        }

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
            => MayMatchPage(columnName, physicalType, isUnsigned: false, minBytes, maxBytes, isNullPage);

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, bool isUnsigned, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
        {
            if (!string.Equals(_column, columnName, StringComparison.OrdinalIgnoreCase)) return true;
            if (isNullPage) return false;
            if (minBytes.IsEmpty && maxBytes.IsEmpty) return true;
            return MayMatchBounds(physicalType, isUnsigned, minBytes, maxBytes);
        }

        private bool MayMatchBounds(ParquetType pType, bool isUnsigned, ReadOnlySpan<byte> minRaw, ReadOnlySpan<byte> maxRaw)
        {
            if (_value.IsNaN) return true;
            if (!ParquetValue.TryDecodeStatBound(minRaw, pType, isUnsigned, out var minVal) ||
                !ParquetValue.TryDecodeStatBound(maxRaw, pType, isUnsigned, out var maxVal))
            {
                return true;
            }
            if (minVal.IsNaN || maxVal.IsNaN) return true;

            bool useUnsigned64 = isUnsigned && pType == ParquetType.Int64;
            return _op switch
            {
                ComparisonOp.Eq => _value.CompareTo(minVal, useUnsigned64) >= 0 && _value.CompareTo(maxVal, useUnsigned64) <= 0,
                ComparisonOp.Neq => !(_value.CompareTo(minVal, useUnsigned64) == 0 && _value.CompareTo(maxVal, useUnsigned64) == 0),
                ComparisonOp.Gt => maxVal.CompareTo(_value, useUnsigned64) > 0,
                ComparisonOp.Gte => maxVal.CompareTo(_value, useUnsigned64) >= 0,
                ComparisonOp.Lt => minVal.CompareTo(_value, useUnsigned64) < 0,
                ComparisonOp.Lte => minVal.CompareTo(_value, useUnsigned64) <= 0,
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
            => MayMatchStats(name =>
            {
                var e = resolver(name);
                return e.HasValue ? (e.Value.Type, false, e.Value.Stats, e.Value.Bloom) : null;
            });

        internal override bool MayMatchStats(Func<string, (ParquetType Type, bool IsUnsigned, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        {
            var entry = resolver(_column);
            if (!entry.HasValue) return true;
            var (pType, isUnsigned, stats, bloom) = entry.Value;

            if (_values.Count == 0) return false;

            bool useUnsigned64 = isUnsigned && pType == ParquetType.Int64;
            for (int i = 0; i < _values.Count; i++)
            {
                var v = _values[i];
                if (v.IsNaN) return true;
                bool bloomOk = bloom == null || v.IsZeroFloatOrDouble || !v.TryToPlainBytesForType(pType, out byte[] plain) || bloom.MightContain(plain);
                if (!bloomOk) continue;

                if (stats == null) return true;
                byte[]? minRaw = stats.MinValue ?? stats.Min;
                byte[]? maxRaw = stats.MaxValue ?? stats.Max;
                if (minRaw == null || maxRaw == null) return true;

                if (!ParquetValue.TryDecodeStatBound(minRaw, pType, isUnsigned, out var minVal) ||
                    !ParquetValue.TryDecodeStatBound(maxRaw, pType, isUnsigned, out var maxVal))
                {
                    return true;
                }
                if (minVal.IsNaN || maxVal.IsNaN) return true;

                if (v.CompareTo(minVal, useUnsigned64) >= 0 && v.CompareTo(maxVal, useUnsigned64) <= 0)
                {
                    return true;
                }
            }

            return false;
        }

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
            => MayMatchPage(columnName, physicalType, isUnsigned: false, minBytes, maxBytes, isNullPage);

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, bool isUnsigned, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
        {
            if (!string.Equals(_column, columnName, StringComparison.OrdinalIgnoreCase)) return true;
            if (isNullPage || _values.Count == 0) return false;
            if (!ParquetValue.TryDecodeStatBound(minBytes, physicalType, isUnsigned, out var minVal) ||
                !ParquetValue.TryDecodeStatBound(maxBytes, physicalType, isUnsigned, out var maxVal))
            {
                return true;
            }
            if (minVal.IsNaN || maxVal.IsNaN) return true;

            bool useUnsigned64 = isUnsigned && physicalType == ParquetType.Int64;
            for (int i = 0; i < _values.Count; i++)
            {
                var v = _values[i];
                if (v.IsNaN) return true;
                if (v.CompareTo(minVal, useUnsigned64) >= 0 && v.CompareTo(maxVal, useUnsigned64) <= 0)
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

        internal override bool MayMatchStats(Func<string, (ParquetType Type, bool IsUnsigned, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        {
            return _isAnd
                ? _left.MayMatchStats(resolver) && _right.MayMatchStats(resolver)
                : _left.MayMatchStats(resolver) || _right.MayMatchStats(resolver);
        }

        internal override bool MayMatchStats(Func<string, (ParquetType Type, ParquetStatistics? Stats, ParquetBloomFilter? Bloom)?> resolver)
        {
            return _isAnd
                ? _left.MayMatchStats(resolver) && _right.MayMatchStats(resolver)
                : _left.MayMatchStats(resolver) || _right.MayMatchStats(resolver);
        }

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, bool isUnsigned, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
        {
            return _isAnd
                ? _left.MayMatchPage(columnName, physicalType, isUnsigned, minBytes, maxBytes, isNullPage) && _right.MayMatchPage(columnName, physicalType, isUnsigned, minBytes, maxBytes, isNullPage)
                : _left.MayMatchPage(columnName, physicalType, isUnsigned, minBytes, maxBytes, isNullPage) || _right.MayMatchPage(columnName, physicalType, isUnsigned, minBytes, maxBytes, isNullPage);
        }

        internal override bool MayMatchPage(string columnName, ParquetType physicalType, ReadOnlySpan<byte> minBytes, ReadOnlySpan<byte> maxBytes, bool isNullPage)
        {
            return _isAnd
                ? _left.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage) && _right.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage)
                : _left.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage) || _right.MayMatchPage(columnName, physicalType, minBytes, maxBytes, isNullPage);
        }
    }
}
