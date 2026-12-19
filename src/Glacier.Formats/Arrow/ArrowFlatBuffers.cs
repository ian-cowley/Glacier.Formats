namespace Glacier.Formats.Arrow;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class ArrowFlatBuffers
{
    public const byte MessageHeaderSchema = 1;
    public const byte MessageHeaderDictionaryBatch = 2;
    public const byte MessageHeaderRecordBatch = 3;

    private const short MetadataVersionV5 = 4;

    private const byte TypeNull = 1;
    private const byte TypeInt = 2;
    private const byte TypeFloatingPoint = 3;
    private const byte TypeBinary = 4;
    private const byte TypeUtf8 = 5;
    private const byte TypeBool = 6;
    private const byte TypeDecimal = 7;
    private const byte TypeDate = 8;
    private const byte TypeTime = 9;
    private const byte TypeTimestamp = 10;
    private const byte TypeList = 12;
    private const byte TypeStruct = 13;
    private const byte TypeFixedSizeBinary = 15;
    private const byte TypeMap = 17;
    private const byte TypeDuration = 18;
    private const byte TypeLargeBinary = 19;
    private const byte TypeLargeUtf8 = 20;

    internal sealed class ParsedFieldMeta
    {
        public ArrowField Field { get; init; } = null!;
        public long? DictionaryId { get; init; }
        public ArrowTypeId DictionaryIndexType { get; init; } = ArrowTypeId.Int32;
        public List<ParsedFieldMeta> Children { get; init; } = [];
    }

    internal readonly struct ParsedMessage
    {
        public byte HeaderType { get; init; }
        public int HeaderTableOffset { get; init; }
        public long BodyLength { get; init; }
    }

    internal readonly struct BlockInfo
    {
        public long Offset { get; init; }
        public int MetaDataLength { get; init; }
        public long BodyLength { get; init; }
    }

    internal sealed class ParsedFooter
    {
        public ArrowSchema Schema { get; init; } = null!;
        public List<ParsedFieldMeta> FieldDescriptors { get; init; } = [];
        public List<BlockInfo> DictionaryBlocks { get; init; } = [];
        public List<BlockInfo> RecordBatchBlocks { get; init; } = [];
    }

    // =========================================================================
    // WRITER
    // =========================================================================

    public static byte[] BuildSchemaMessage(ArrowSchema schema)
    {
        var fb = new FlatBufferWriter(1024);
        int schemaTable = WriteSchemaTable(fb, schema);

        fb.StartTable(4);
        fb.AddInt16(0, MetadataVersionV5);
        fb.AddByte(1, MessageHeaderSchema);
        fb.AddOffset(2, schemaTable);
        fb.AddInt64(3, 0L);
        int msg = fb.EndTable();
        fb.Finish(msg);
        return fb.ToSizedArray();
    }

    public static byte[] BuildRecordBatchMessage(
        int rowCount,
        IReadOnlyList<ArrowFieldNode> nodes,
        IReadOnlyList<ArrowBuffer> buffers,
        ArrowIpcCompressionCodec compression,
        long bodyLength)
    {
        var fb = new FlatBufferWriter(1024);

        int compTable = 0;
        if (compression != ArrowIpcCompressionCodec.None)
        {
            byte codecId = compression == ArrowIpcCompressionCodec.Lz4Frame ? (byte)0 : (byte)1;
            fb.StartTable(2);
            fb.AddByte(0, codecId, force: true);
            fb.AddByte(1, 0, force: true); // BodyCompressionMethod.BUFFER = 0
            compTable = fb.EndTable();
        }

        // Write buffers vector (16 bytes per Buffer struct, 8-byte aligned, written in reverse)
        fb.StartVector(16, buffers.Count, 8);
        for (int i = buffers.Count - 1; i >= 0; i--)
        {
            fb.Prep(8, 16);
            fb.PutInt64(buffers[i].Length);
            fb.PutInt64(buffers[i].Offset);
        }
        int buffersVec = fb.EndVector();

        // Write nodes vector (16 bytes per FieldNode struct, 8-byte aligned, written in reverse)
        fb.StartVector(16, nodes.Count, 8);
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            fb.Prep(8, 16);
            fb.PutInt64(nodes[i].NullCount);
            fb.PutInt64(nodes[i].Length);
        }
        int nodesVec = fb.EndVector();

        fb.StartTable(4);
        fb.AddInt64(0, rowCount, force: true);
        fb.AddOffset(1, nodesVec);
        fb.AddOffset(2, buffersVec);
        if (compTable != 0) fb.AddOffset(3, compTable);
        int rb = fb.EndTable();

        fb.StartTable(4);
        fb.AddInt16(0, MetadataVersionV5);
        fb.AddByte(1, MessageHeaderRecordBatch);
        fb.AddOffset(2, rb);
        fb.AddInt64(3, bodyLength, force: true);
        int msg = fb.EndTable();
        fb.Finish(msg);
        return fb.ToSizedArray();
    }

    public static byte[] BuildFooter(ArrowSchema schema, IReadOnlyList<(long Offset, int MetaLen, long BodyLen)> blocks)
    {
        var fb = new FlatBufferWriter(1024);
        int schemaTable = WriteSchemaTable(fb, schema);

        // Empty dictionaries vector
        fb.StartVector(24, 0, 8);
        int dictsVec = fb.EndVector();

        // Block struct: offset (i64 @ 0), metaDataLength (i32 @ 8 + 4 pad), bodyLength (i64 @ 16)
        fb.StartVector(24, blocks.Count, 8);
        for (int i = blocks.Count - 1; i >= 0; i--)
        {
            fb.Prep(8, 24);
            fb.PutInt64(blocks[i].BodyLen);
            fb.Pad(4);
            fb.PutInt32(blocks[i].MetaLen);
            fb.PutInt64(blocks[i].Offset);
        }
        int rbVec = fb.EndVector();

        fb.StartTable(4);
        fb.AddInt16(0, MetadataVersionV5);
        fb.AddOffset(1, schemaTable);
        fb.AddOffset(2, dictsVec);
        fb.AddOffset(3, rbVec);
        int footer = fb.EndTable();
        fb.Finish(footer);
        return fb.ToSizedArray();
    }

    private static int WriteSchemaTable(FlatBufferWriter fb, ArrowSchema schema)
    {
        int[] fieldOffsets = new int[schema.FieldCount];
        for (int i = 0; i < schema.FieldCount; i++)
        {
            fieldOffsets[i] = WriteFieldTable(fb, schema.GetField(i));
        }

        fb.StartVector(4, fieldOffsets.Length, 4);
        for (int i = fieldOffsets.Length - 1; i >= 0; i--)
        {
            fb.AddOffsetElement(fieldOffsets[i]);
        }
        int fieldsVec = fb.EndVector();

        fb.StartTable(2);
        fb.AddInt16(0, 0, force: true); // Endianness.Little = 0
        fb.AddOffset(1, fieldsVec);
        return fb.EndTable();
    }

    private static int WriteFieldTable(FlatBufferWriter fb, ArrowField field)
    {
        int nameOff = fb.CreateString(field.Name);

        int childrenVec = 0;
        if (field.Children.Count > 0)
        {
            int[] childOffs = new int[field.Children.Count];
            for (int c = 0; c < field.Children.Count; c++)
            {
                childOffs[c] = WriteFieldTable(fb, field.Children[c]);
            }
            fb.StartVector(4, childOffs.Length, 4);
            for (int c = childOffs.Length - 1; c >= 0; c--)
            {
                fb.AddOffsetElement(childOffs[c]);
            }
            childrenVec = fb.EndVector();
        }
        else
        {
            fb.StartVector(4, 0, 4);
            childrenVec = fb.EndVector();
        }

        (byte typeKind, int typeTable) = WriteTypeTable(fb, field);

        fb.StartTable(6);
        fb.AddOffset(0, nameOff);
        fb.AddByte(1, field.IsNullable ? (byte)1 : (byte)0, force: true);
        fb.AddByte(2, typeKind);
        fb.AddOffset(3, typeTable);
        fb.AddOffset(5, childrenVec);
        return fb.EndTable();
    }

    private static (byte TypeKind, int TableOffset) WriteTypeTable(FlatBufferWriter fb, ArrowField field)
    {
        switch (field.DataType.Id)
        {
            case ArrowTypeId.Null:
                fb.StartTable(0); return (TypeNull, fb.EndTable());
            case ArrowTypeId.Boolean:
                fb.StartTable(0); return (TypeBool, fb.EndTable());
            case ArrowTypeId.Int8: return WriteIntType(fb, 8, true);
            case ArrowTypeId.UInt8: return WriteIntType(fb, 8, false);
            case ArrowTypeId.Int16: return WriteIntType(fb, 16, true);
            case ArrowTypeId.UInt16: return WriteIntType(fb, 16, false);
            case ArrowTypeId.Int32: return WriteIntType(fb, 32, true);
            case ArrowTypeId.UInt32: return WriteIntType(fb, 32, false);
            case ArrowTypeId.Int64: return WriteIntType(fb, 64, true);
            case ArrowTypeId.UInt64: return WriteIntType(fb, 64, false);
            case ArrowTypeId.Float16: return WriteFloatType(fb, 0);
            case ArrowTypeId.Float: return WriteFloatType(fb, 1);
            case ArrowTypeId.Double: return WriteFloatType(fb, 2);
            case ArrowTypeId.Utf8:
                fb.StartTable(0); return (TypeUtf8, fb.EndTable());
            case ArrowTypeId.Binary:
                fb.StartTable(0); return (TypeBinary, fb.EndTable());
            case ArrowTypeId.LargeUtf8:
                fb.StartTable(0); return (TypeLargeUtf8, fb.EndTable());
            case ArrowTypeId.LargeBinary:
                fb.StartTable(0); return (TypeLargeBinary, fb.EndTable());
            case ArrowTypeId.FixedSizeBinary:
                fb.StartTable(1);
                fb.AddInt32(0, field.FixedByteWidth > 0 ? field.FixedByteWidth : 16, force: true);
                return (TypeFixedSizeBinary, fb.EndTable());
            case ArrowTypeId.Decimal128:
                fb.StartTable(3);
                fb.AddInt32(0, field.DecimalPrecision > 0 ? field.DecimalPrecision : 38, force: true);
                fb.AddInt32(1, field.DecimalScale, force: true);
                fb.AddInt32(2, 128, force: true);
                return (TypeDecimal, fb.EndTable());
            case ArrowTypeId.Date32:
                fb.StartTable(1); fb.AddInt16(0, 0, force: true); return (TypeDate, fb.EndTable());
            case ArrowTypeId.Date64:
                fb.StartTable(1); fb.AddInt16(0, 1, force: true); return (TypeDate, fb.EndTable());
            case ArrowTypeId.Time64:
                fb.StartTable(2);
                fb.AddInt16(0, 2, force: true); // MICROSECOND
                fb.AddInt32(1, 64, force: true);
                return (TypeTime, fb.EndTable());
            case ArrowTypeId.Timestamp:
                fb.StartTable(2);
                fb.AddInt16(0, 2, force: true); // MICROSECOND
                return (TypeTimestamp, fb.EndTable());
            case ArrowTypeId.Duration:
                fb.StartTable(1);
                fb.AddInt16(0, 2, force: true);
                return (TypeDuration, fb.EndTable());
            case ArrowTypeId.Struct:
                fb.StartTable(0); return (TypeStruct, fb.EndTable());
            case ArrowTypeId.List:
                fb.StartTable(0); return (TypeList, fb.EndTable());
            case ArrowTypeId.Map:
                fb.StartTable(1); fb.AddByte(0, 0, force: true); return (TypeMap, fb.EndTable());
            default:
                fb.StartTable(0); return (TypeBinary, fb.EndTable());
        }
    }

    private static (byte, int) WriteIntType(FlatBufferWriter fb, int bitWidth, bool isSigned)
    {
        fb.StartTable(2);
        fb.AddInt32(0, bitWidth, force: true);
        fb.AddByte(1, isSigned ? (byte)1 : (byte)0, force: true);
        return (TypeInt, fb.EndTable());
    }

    private static (byte, int) WriteFloatType(FlatBufferWriter fb, short precision)
    {
        fb.StartTable(1);
        fb.AddInt16(0, precision, force: true);
        return (TypeFloatingPoint, fb.EndTable());
    }

    // =========================================================================
    // READER
    // =========================================================================

    public static ParsedMessage ParseMessage(ReadOnlySpan<byte> buf)
    {
        var r = new FlatBufferReader(buf);
        int msgTable = r.GetRootTableOffset();
        byte headerType = r.GetFieldByte(msgTable, 1, 0);
        int headerRel = r.GetFieldOffset(msgTable, 2);
        int headerTable = headerRel != 0 ? r.Indirect(headerRel) : 0;
        long bodyLen = r.GetFieldInt64(msgTable, 3, 0);
        return new ParsedMessage { HeaderType = headerType, HeaderTableOffset = headerTable, BodyLength = bodyLen };
    }

    private const int MaxNestingDepth = 64;
    private const int MaxVectorLength = 1_000_000;

    public static (ArrowSchema Schema, List<ParsedFieldMeta> FieldMetas) ParseSchema(ReadOnlySpan<byte> buf, int schemaTableOffset)
    {
        var r = new FlatBufferReader(buf);
        int fieldsVecPos = r.GetFieldOffset(schemaTableOffset, 1);
        if (fieldsVecPos == 0)
        {
            return (new ArrowSchema([]), []);
        }

        int vecStart = r.Indirect(fieldsVecPos);
        int count = r.GetVectorLength(vecStart);
        ValidateVectorBounds(count, vecStart, 4, r.Span.Length, "Schema.fields");
        var fields = new List<ArrowField>(count);
        var metas = new List<ParsedFieldMeta>(count);

        for (int i = 0; i < count; i++)
        {
            int elemTable = r.GetVectorTableElement(vecStart, i);
            var meta = ParseField(r, elemTable, 0);
            metas.Add(meta);
            fields.Add(meta.Field);
        }

        return (new ArrowSchema(fields), metas);
    }

    private static void ValidateVectorBounds(int count, int vecStart, int elemSize, int spanLen, string label)
    {
        if (count < 0 || count > MaxVectorLength)
        {
            throw new InvalidDataException($"Invalid FlatBuffer vector length ({count}) for {label}.");
        }
        long byteEnd = (long)vecStart + 4L + (long)count * elemSize;
        if (vecStart < 0 || byteEnd > spanLen)
        {
            throw new InvalidDataException($"FlatBuffer vector '{label}' exceeds buffer bounds.");
        }
    }

    public static ParsedFooter ParseFooter(ReadOnlySpan<byte> buf)
    {
        var r = new FlatBufferReader(buf);
        int footerTable = r.GetRootTableOffset();

        int schemaSlot = r.GetFieldOffset(footerTable, 1);
        if (schemaSlot == 0) throw new InvalidDataException("Apache Arrow Footer missing Schema.");
        (ArrowSchema schema, List<ParsedFieldMeta> fieldMetas) = ParseSchema(buf, r.Indirect(schemaSlot));

        var dictBlocks = ParseBlocks(r, footerTable, 2);
        var rbBlocks = ParseBlocks(r, footerTable, 3);

        return new ParsedFooter
        {
            Schema = schema,
            FieldDescriptors = fieldMetas,
            DictionaryBlocks = dictBlocks,
            RecordBatchBlocks = rbBlocks
        };
    }

    private static List<BlockInfo> ParseBlocks(FlatBufferReader r, int footerTable, int slot)
    {
        int slotPos = r.GetFieldOffset(footerTable, slot);
        if (slotPos == 0) return [];
        int vecStart = r.Indirect(slotPos);
        int count = r.GetVectorLength(vecStart);
        ValidateVectorBounds(count, vecStart, 24, r.Span.Length, "Footer.blocks");
        var list = new List<BlockInfo>(count);
        int dataStart = vecStart + 4;
        for (int i = 0; i < count; i++)
        {
            int elemPos = dataStart + i * 24;
            long off = BinaryPrimitives.ReadInt64LittleEndian(r.Span.Slice(elemPos, 8));
            int metaLen = BinaryPrimitives.ReadInt32LittleEndian(r.Span.Slice(elemPos + 8, 4));
            long bodyLen = BinaryPrimitives.ReadInt64LittleEndian(r.Span.Slice(elemPos + 16, 8));
            list.Add(new BlockInfo { Offset = off, MetaDataLength = metaLen, BodyLength = bodyLen });
        }
        return list;
    }

    private static ParsedFieldMeta ParseField(FlatBufferReader r, int fieldTable, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"Arrow schema nesting depth exceeds maximum ({MaxNestingDepth}).");
        }
        string name = r.GetFieldString(fieldTable, 0) ?? string.Empty;
        bool nullable = r.GetFieldByte(fieldTable, 1, 1) != 0;
        byte typeKind = r.GetFieldByte(fieldTable, 2, 0);
        int typeSlot = r.GetFieldOffset(fieldTable, 3);
        int typeTable = typeSlot != 0 ? r.Indirect(typeSlot) : 0;

        long? dictId = null;
        ArrowTypeId dictIdxType = ArrowTypeId.Int32;
        int dictSlot = r.GetFieldOffset(fieldTable, 4);
        if (dictSlot != 0)
        {
            int dictTable = r.Indirect(dictSlot);
            dictId = r.GetFieldInt64(dictTable, 0, 0);
            int idxSlot = r.GetFieldOffset(dictTable, 1);
            if (idxSlot != 0)
            {
                int idxTable = r.Indirect(idxSlot);
                int bw = r.GetFieldInt32(idxTable, 0, 32);
                bool signed = r.GetFieldByte(idxTable, 1, 1) != 0;
                dictIdxType = (bw, signed) switch
                {
                    (8, true) => ArrowTypeId.Int8,
                    (8, false) => ArrowTypeId.UInt8,
                    (16, true) => ArrowTypeId.Int16,
                    (16, false) => ArrowTypeId.UInt16,
                    (32, false) => ArrowTypeId.UInt32,
                    (64, true) => ArrowTypeId.Int64,
                    (64, false) => ArrowTypeId.UInt64,
                    _ => ArrowTypeId.Int32
                };
            }
        }

        var childMetas = new List<ParsedFieldMeta>();
        var childFields = new List<ArrowField>();
        int childrenSlot = r.GetFieldOffset(fieldTable, 5);
        if (childrenSlot != 0)
        {
            int vec = r.Indirect(childrenSlot);
            int childCount = r.GetVectorLength(vec);
            ValidateVectorBounds(childCount, vec, 4, r.Span.Length, "Field.children");
            for (int c = 0; c < childCount; c++)
            {
                var cm = ParseField(r, r.GetVectorTableElement(vec, c), depth + 1);
                childMetas.Add(cm);
                childFields.Add(cm.Field);
            }
        }

        ArrowField arrowField = MapFlatBufferType(name, nullable, typeKind, typeTable, r, childFields);
        return new ParsedFieldMeta
        {
            Field = arrowField,
            DictionaryId = dictId,
            DictionaryIndexType = dictIdxType,
            Children = childMetas
        };
    }

    private static ArrowField MapFlatBufferType(
        string name,
        bool nullable,
        byte typeKind,
        int typeTable,
        FlatBufferReader r,
        List<ArrowField> children)
    {
        switch (typeKind)
        {
            case TypeNull: return new ArrowField(name, ArrowType.Null, nullable);
            case TypeBool: return new ArrowField(name, ArrowType.Boolean, nullable);
            case TypeInt:
            {
                int bw = typeTable != 0 ? r.GetFieldInt32(typeTable, 0, 32) : 32;
                bool signed = typeTable == 0 || r.GetFieldByte(typeTable, 1, 1) != 0;
                ArrowType t = (bw, signed) switch
                {
                    (8, true) => ArrowType.Int8,
                    (8, false) => ArrowType.UInt8,
                    (16, true) => ArrowType.Int16,
                    (16, false) => ArrowType.UInt16,
                    (32, true) => ArrowType.Int32,
                    (32, false) => ArrowType.UInt32,
                    (64, true) => ArrowType.Int64,
                    (64, false) => ArrowType.UInt64,
                    _ => ArrowType.Int32
                };
                return new ArrowField(name, t, nullable);
            }
            case TypeFloatingPoint:
            {
                short prec = typeTable != 0 ? r.GetFieldInt16(typeTable, 0, 1) : (short)1;
                ArrowType t = prec switch
                {
                    0 => ArrowType.Float16,
                    1 => ArrowType.Float,
                    _ => ArrowType.Double
                };
                return new ArrowField(name, t, nullable);
            }
            case TypeUtf8: return new ArrowField(name, ArrowType.Utf8, nullable);
            case TypeBinary: return new ArrowField(name, ArrowType.Binary, nullable);
            case TypeLargeUtf8: return new ArrowField(name, ArrowType.LargeUtf8, nullable);
            case TypeLargeBinary: return new ArrowField(name, ArrowType.LargeBinary, nullable);
            case TypeFixedSizeBinary:
            {
                int bw = typeTable != 0 ? r.GetFieldInt32(typeTable, 0, 16) : 16;
                return ArrowField.FixedSizeBinary(name, bw, nullable);
            }
            case TypeDecimal:
            {
                int prec = typeTable != 0 ? r.GetFieldInt32(typeTable, 0, 38) : 38;
                int scale = typeTable != 0 ? r.GetFieldInt32(typeTable, 1, 0) : 0;
                return ArrowField.Decimal(name, prec, scale, nullable);
            }
            case TypeDate:
            {
                short unit = typeTable != 0 ? r.GetFieldInt16(typeTable, 0, 0) : (short)0;
                return new ArrowField(name, unit == 0 ? ArrowType.Date32 : ArrowType.Date64, nullable);
            }
            case TypeTime: return new ArrowField(name, ArrowType.Time64, nullable);
            case TypeTimestamp: return new ArrowField(name, ArrowType.Timestamp, nullable);
            case TypeDuration: return new ArrowField(name, ArrowType.Duration, nullable);
            case TypeStruct: return ArrowField.Struct(name, children, nullable);
            case TypeList: return new ArrowField(name, ArrowType.List, nullable, children);
            case TypeMap: return new ArrowField(name, ArrowType.Map, nullable, children);
            default: return new ArrowField(name, ArrowType.Binary, nullable);
        }
    }

    public static ArrowRecordBatch ParseRecordBatchMessage(
        ReadOnlySpan<byte> metaBuf,
        int rbTableOffset,
        ArrowSchema schema,
        List<ParsedFieldMeta> fieldMetas,
        byte[] body,
        Dictionary<long, ArrowColumn> dictionaries)
    {
        var r = new FlatBufferReader(metaBuf);
        long rowCount64 = r.GetFieldInt64(rbTableOffset, 0, 0);
        int rowCount = checked((int)rowCount64);

        var nodes = ParseFieldNodes(r, rbTableOffset, 1);
        var buffers = ParseBuffers(r, rbTableOffset, 2);

        ArrowIpcCompressionCodec codec = ArrowIpcCompressionCodec.None;
        int compSlot = r.GetFieldOffset(rbTableOffset, 3);
        if (compSlot != 0)
        {
            int compTable = r.Indirect(compSlot);
            byte rawCodec = r.GetFieldByte(compTable, 0, 0);
            codec = rawCodec switch
            {
                0 => ArrowIpcCompressionCodec.Lz4Frame,
                1 => ArrowIpcCompressionCodec.Zstd,
                _ => throw new NotSupportedException($"Unsupported Apache Arrow BodyCompression codec id {rawCodec}.")
            };
        }

        int nodeCursor = 0;
        int bufCursor = 0;
        var columns = new ArrowColumn[fieldMetas.Count];
        for (int i = 0; i < fieldMetas.Count; i++)
        {
            columns[i] = BuildColumn(fieldMetas[i], nodes, buffers, body, codec, dictionaries, ref nodeCursor, ref bufCursor, 0);
        }

        return new ArrowRecordBatch(schema, rowCount, columns);
    }

    public static void ParseDictionaryBatchMessage(
        ReadOnlySpan<byte> metaBuf,
        int dictBatchTableOffset,
        List<ParsedFieldMeta> fieldMetas,
        byte[] body,
        Dictionary<long, ArrowColumn> dictionaries)
    {
        var r = new FlatBufferReader(metaBuf);
        long id = r.GetFieldInt64(dictBatchTableOffset, 0, 0);
        bool isDelta = r.GetFieldByte(dictBatchTableOffset, 2, 0) != 0;
        if (isDelta)
        {
            throw new NotSupportedException("Apache Arrow delta DictionaryBatch (isDelta=true) is not supported.");
        }
        int dataSlot = r.GetFieldOffset(dictBatchTableOffset, 1);
        if (dataSlot == 0) throw new InvalidDataException("DictionaryBatch missing data RecordBatch.");
        int rbTable = r.Indirect(dataSlot);

        ParsedFieldMeta? targetMeta = FindDictionaryFieldMeta(fieldMetas, id, 0);
        if (targetMeta == null) return;

        var dictValueMeta = new ParsedFieldMeta
        {
            Field = targetMeta.Field,
            Children = targetMeta.Children
        };
        var dictSchema = new ArrowSchema([targetMeta.Field]);
        var batch = ParseRecordBatchMessage(metaBuf, rbTable, dictSchema, [dictValueMeta], body, dictionaries);
        dictionaries[id] = batch.Column(0);
    }

    private static ParsedFieldMeta? FindDictionaryFieldMeta(List<ParsedFieldMeta> metas, long id, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"Arrow dictionary field nesting depth exceeds maximum ({MaxNestingDepth}).");
        }
        for (int i = 0; i < metas.Count; i++)
        {
            if (metas[i].DictionaryId == id) return metas[i];
            if (metas[i].Children.Count > 0)
            {
                var found = FindDictionaryFieldMeta(metas[i].Children, id, depth + 1);
                if (found != null) return found;
            }
        }
        return null;
    }

    private static ArrowColumn BuildColumn(
        ParsedFieldMeta meta,
        List<ArrowFieldNode> nodes,
        List<ArrowBuffer> buffers,
        byte[] body,
        ArrowIpcCompressionCodec codec,
        Dictionary<long, ArrowColumn> dictionaries,
        ref int nodeCursor,
        ref int bufCursor,
        int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"Arrow column nesting depth exceeds maximum ({MaxNestingDepth}).");
        }
        if (nodeCursor >= nodes.Count)
        {
            throw new InvalidDataException("Arrow RecordBatch missing FieldNode entry.");
        }
        ArrowFieldNode node = nodes[nodeCursor++];
        if (node.Length < 0 || node.NullCount < 0 || node.NullCount > node.Length || node.Length > int.MaxValue || node.NullCount > int.MaxValue)
        {
            throw new InvalidDataException($"Invalid Arrow FieldNode length ({node.Length}) or nullCount ({node.NullCount}).");
        }
        int len = (int)node.Length;
        int nullCount = (int)node.NullCount;

        if (meta.DictionaryId.HasValue)
        {
            if (bufCursor + 2 > buffers.Count)
            {
                throw new InvalidDataException("Arrow RecordBatch missing dictionary column buffers.");
            }
            // Dictionary-encoded column: validity bitmap + index buffer
            ReadOnlyMemory<byte> nullBmp = ReadBodyBuffer(buffers[bufCursor++], body, codec);
            ReadOnlyMemory<byte> idxBuf = ReadBodyBuffer(buffers[bufCursor++], body, codec);
            if (!dictionaries.TryGetValue(meta.DictionaryId.Value, out var dictCol))
            {
                throw new InvalidDataException($"Missing DictionaryBatch for dictionary id {meta.DictionaryId.Value}.");
            }
            return MaterializeDictionaryColumn(meta.Field, meta.DictionaryIndexType, len, nullCount, nullBmp, idxBuf, dictCol);
        }

        if (meta.Field.DataType.Id == ArrowTypeId.Null)
        {
            return new ArrowColumn(meta.Field, len, nullCount, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
        }

        if (bufCursor >= buffers.Count)
        {
            throw new InvalidDataException("Arrow RecordBatch missing validity buffer entry.");
        }
        ReadOnlyMemory<byte> validity = ReadBodyBuffer(buffers[bufCursor++], body, codec);
        if (nullCount == 0) validity = ReadOnlyMemory<byte>.Empty;

        if (meta.Field.DataType.Id == ArrowTypeId.Struct)
        {
            var children = new ArrowColumn[meta.Children.Count];
            for (int c = 0; c < meta.Children.Count; c++)
            {
                children[c] = BuildColumn(meta.Children[c], nodes, buffers, body, codec, dictionaries, ref nodeCursor, ref bufCursor, depth + 1);
            }
            return new ArrowColumn(meta.Field, len, nullCount, validity, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, children);
        }

        if (meta.Field.DataType.Id is ArrowTypeId.List or ArrowTypeId.Map)
        {
            if (bufCursor >= buffers.Count)
            {
                throw new InvalidDataException("Arrow RecordBatch missing list/map offsets buffer entry.");
            }
            ReadOnlyMemory<byte> listOffsets = ReadBodyBuffer(buffers[bufCursor++], body, codec);
            var children = new ArrowColumn[meta.Children.Count];
            for (int c = 0; c < meta.Children.Count; c++)
            {
                children[c] = BuildColumn(meta.Children[c], nodes, buffers, body, codec, dictionaries, ref nodeCursor, ref bufCursor, depth + 1);
            }
            return new ArrowColumn(meta.Field, len, nullCount, validity, listOffsets, ReadOnlyMemory<byte>.Empty, children);
        }

        if (meta.Field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary or ArrowTypeId.LargeUtf8 or ArrowTypeId.LargeBinary)
        {
            if (bufCursor + 2 > buffers.Count)
            {
                throw new InvalidDataException("Arrow RecordBatch missing variable-width column buffers.");
            }
            ReadOnlyMemory<byte> offsets = ReadBodyBuffer(buffers[bufCursor++], body, codec);
            ReadOnlyMemory<byte> data = ReadBodyBuffer(buffers[bufCursor++], body, codec);
            return new ArrowColumn(meta.Field, len, nullCount, validity, offsets, data);
        }

        if (bufCursor >= buffers.Count)
        {
            throw new InvalidDataException("Arrow RecordBatch missing fixed-width data buffer entry.");
        }
        ReadOnlyMemory<byte> fixedData = ReadBodyBuffer(buffers[bufCursor++], body, codec);
        return new ArrowColumn(meta.Field, len, nullCount, validity, ReadOnlyMemory<byte>.Empty, fixedData);
    }

    private static ArrowColumn MaterializeDictionaryColumn(
        ArrowField field,
        ArrowTypeId indexType,
        int length,
        int nullCount,
        ReadOnlyMemory<byte> nullBmp,
        ReadOnlyMemory<byte> idxBuf,
        ArrowColumn dictCol)
    {
        if (nullCount > 0 && !nullBmp.IsEmpty && nullBmp.Length < (length + 7) >> 3)
        {
            throw new InvalidDataException("Arrow dictionary validity bitmap is truncated.");
        }

        int idxWidth = indexType switch
        {
            ArrowTypeId.Int8 or ArrowTypeId.UInt8 => 1,
            ArrowTypeId.Int16 or ArrowTypeId.UInt16 => 2,
            ArrowTypeId.Int64 or ArrowTypeId.UInt64 => 8,
            _ => 4
        };
        if (idxBuf.Length < (long)length * idxWidth)
        {
            throw new InvalidDataException("Arrow dictionary index buffer is truncated.");
        }

        if (field.DataType.Id is ArrowTypeId.LargeUtf8 or ArrowTypeId.LargeBinary or ArrowTypeId.Boolean or ArrowTypeId.Struct or ArrowTypeId.List or ArrowTypeId.Map or ArrowTypeId.Null)
        {
            throw new NotSupportedException($"Dictionary-encoded Arrow column type '{field.DataType.Id}' is not supported.");
        }

        if (field.DataType.Id is ArrowTypeId.Utf8 or ArrowTypeId.Binary)
        {
            if (dictCol.Field.DataType.Id is not (ArrowTypeId.Utf8 or ArrowTypeId.Binary))
            {
                throw new InvalidDataException($"Dictionary value type '{dictCol.Field.DataType.Id}' does not match field type '{field.DataType.Id}'.");
            }
            if (length >= int.MaxValue)
            {
                throw new InvalidDataException($"Arrow dictionary column length ({length}) exceeds supported maximum.");
            }
            int[] offsets = GC.AllocateUninitializedArray<int>(length + 1);
            using var writer = new Glacier.Formats.Parquet.PooledBufferWriter(Math.Max(length * 8, 64));
            for (int i = 0; i < length; i++)
            {
                offsets[i] = writer.WrittenCount;
                if (nullCount > 0 && !nullBmp.IsEmpty && (nullBmp.Span[i >> 3] & (1 << (i & 7))) == 0)
                {
                    continue;
                }
                int dictIdx = ReadDictIndex(idxBuf.Span, indexType, i);
                if (dictIdx < 0 || dictIdx >= dictCol.Length)
                {
                    throw new InvalidDataException($"Arrow dictionary index {dictIdx} out of range [0, {dictCol.Length}).");
                }
                var bytes = dictCol.GetBytes(dictIdx);
                if (!bytes.IsEmpty)
                {
                    Span<byte> dst = writer.GetSpan(bytes.Length);
                    bytes.CopyTo(dst);
                    writer.Advance(bytes.Length);
                }
            }
            offsets[length] = writer.WrittenCount;
            return new ArrowColumn(field, length, nullCount, nullCount > 0 ? nullBmp : ReadOnlyMemory<byte>.Empty,
                MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray(),
                writer.WrittenCount == 0 ? [] : writer.WrittenSpan.ToArray());
        }

        int width = field.EffectiveByteWidth;
        if (width <= 0) width = 4;
        long totalBytes = (long)length * width;
        if (totalBytes > Array.MaxLength)
        {
            throw new InvalidDataException($"Arrow dictionary column byte size ({totalBytes}) exceeds maximum array length.");
        }
        byte[] data = new byte[(int)totalBytes];
        for (int i = 0; i < length; i++)
        {
            if (nullCount > 0 && !nullBmp.IsEmpty && (nullBmp.Span[i >> 3] & (1 << (i & 7))) == 0) continue;
            int dictIdx = ReadDictIndex(idxBuf.Span, indexType, i);
            if (dictIdx < 0 || dictIdx >= dictCol.Length)
            {
                throw new InvalidDataException($"Arrow dictionary index {dictIdx} out of range [0, {dictCol.Length}).");
            }
            long srcOff = (long)dictIdx * width;
            if (srcOff + width > dictCol.DataBuffer.Length)
            {
                throw new InvalidDataException($"Arrow dictionary value buffer truncated at index {dictIdx}.");
            }
            dictCol.DataBuffer.Span.Slice((int)srcOff, width).CopyTo(data.AsSpan(i * width, width));
        }
        return new ArrowColumn(field, length, nullCount, nullCount > 0 ? nullBmp : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, data);
    }

    private static int ReadDictIndex(ReadOnlySpan<byte> idxBuf, ArrowTypeId indexType, int row)
    {
        switch (indexType)
        {
            case ArrowTypeId.Int8: return unchecked((sbyte)idxBuf[row]);
            case ArrowTypeId.UInt8: return idxBuf[row];
            case ArrowTypeId.Int16: return BinaryPrimitives.ReadInt16LittleEndian(idxBuf.Slice(row * 2, 2));
            case ArrowTypeId.UInt16: return BinaryPrimitives.ReadUInt16LittleEndian(idxBuf.Slice(row * 2, 2));
            case ArrowTypeId.Int64:
            {
                long v = BinaryPrimitives.ReadInt64LittleEndian(idxBuf.Slice(row * 8, 8));
                if (v < 0 || v > int.MaxValue) throw new InvalidDataException($"Arrow dictionary index {v} out of Int32 range.");
                return (int)v;
            }
            case ArrowTypeId.UInt64:
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(idxBuf.Slice(row * 8, 8));
                if (v > int.MaxValue) throw new InvalidDataException($"Arrow dictionary index {v} out of Int32 range.");
                return (int)v;
            }
            case ArrowTypeId.UInt32:
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(idxBuf.Slice(row * 4, 4));
                if (v > int.MaxValue) throw new InvalidDataException($"Arrow dictionary index {v} out of Int32 range.");
                return (int)v;
            }
            default:
                return BinaryPrimitives.ReadInt32LittleEndian(idxBuf.Slice(row * 4, 4));
        }
    }

    private static ReadOnlyMemory<byte> ReadBodyBuffer(ArrowBuffer bufDesc, byte[] body, ArrowIpcCompressionCodec codec)
    {
        if (bufDesc.Length == 0) return ReadOnlyMemory<byte>.Empty;
        if (bufDesc.Length < 0 || bufDesc.Offset < 0 || bufDesc.Offset > body.Length || bufDesc.Length > body.Length - bufDesc.Offset)
        {
            throw new InvalidDataException($"Arrow buffer slice (offset={bufDesc.Offset}, length={bufDesc.Length}) exceeds message body length ({body.Length}).");
        }
        int off = (int)bufDesc.Offset;
        int len = (int)bufDesc.Length;
        ReadOnlyMemory<byte> slice = body.AsMemory(off, len);
        return codec == ArrowIpcCompressionCodec.None
            ? slice
            : ArrowBufferCompression.DecompressArrowPrefixedBuffer(slice.Span, codec);
    }

    private static List<ArrowFieldNode> ParseFieldNodes(FlatBufferReader r, int rbTable, int slot)
    {
        int slotPos = r.GetFieldOffset(rbTable, slot);
        if (slotPos == 0) return [];
        int vecStart = r.Indirect(slotPos);
        int count = r.GetVectorLength(vecStart);
        ValidateVectorBounds(count, vecStart, 16, r.Span.Length, "RecordBatch.nodes");
        var list = new List<ArrowFieldNode>(count);
        int dataStart = vecStart + 4;
        for (int i = 0; i < count; i++)
        {
            int pos = dataStart + i * 16;
            long len = BinaryPrimitives.ReadInt64LittleEndian(r.Span.Slice(pos, 8));
            long nulls = BinaryPrimitives.ReadInt64LittleEndian(r.Span.Slice(pos + 8, 8));
            list.Add(new ArrowFieldNode(len, nulls));
        }
        return list;
    }

    private static List<ArrowBuffer> ParseBuffers(FlatBufferReader r, int rbTable, int slot)
    {
        int slotPos = r.GetFieldOffset(rbTable, slot);
        if (slotPos == 0) return [];
        int vecStart = r.Indirect(slotPos);
        int count = r.GetVectorLength(vecStart);
        ValidateVectorBounds(count, vecStart, 16, r.Span.Length, "RecordBatch.buffers");
        var list = new List<ArrowBuffer>(count);
        int dataStart = vecStart + 4;
        for (int i = 0; i < count; i++)
        {
            int pos = dataStart + i * 16;
            long off = BinaryPrimitives.ReadInt64LittleEndian(r.Span.Slice(pos, 8));
            long len = BinaryPrimitives.ReadInt64LittleEndian(r.Span.Slice(pos + 8, 8));
            list.Add(new ArrowBuffer(off, len));
        }
        return list;
    }

    // =========================================================================
    // MINIMAL ZERO-REFLECTION FLATBUFFERS WRITER & READER
    // =========================================================================

    private sealed class FlatBufferWriter
    {
        private byte[] _buf;
        private int _space;
        private int _minAlign = 1;
        private int[] _vtable = new int[16];
        private int _vtableSize;
        private int _objectStart;
        private int _vecCount;

        public FlatBufferWriter(int initialCapacity)
        {
            _buf = new byte[initialCapacity];
            _space = initialCapacity;
        }

        private int Offset => _buf.Length - _space;

        public void Prep(int size, int additionalBytes)
        {
            if (size > _minAlign) _minAlign = size;
            int alignSize = ((~(_buf.Length - _space + additionalBytes)) + 1) & (size - 1);
            while (_space < alignSize + size + additionalBytes)
            {
                Grow();
            }
            Pad(alignSize);
        }

        public void Pad(int byteSize)
        {
            for (int i = 0; i < byteSize; i++) _buf[--_space] = 0;
        }

        private void Grow()
        {
            int oldLen = _buf.Length;
            int newLen = oldLen * 2;
            byte[] next = new byte[newLen];
            Buffer.BlockCopy(_buf, _space, next, newLen - (oldLen - _space), oldLen - _space);
            _space = newLen - (oldLen - _space);
            _buf = next;
        }

        public void PutByte(byte x) { _buf[--_space] = x; }
        public void PutInt16(short x) { _space -= 2; BinaryPrimitives.WriteInt16LittleEndian(_buf.AsSpan(_space, 2), x); }
        public void PutUInt16(ushort x) { _space -= 2; BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_space, 2), x); }
        public void PutInt32(int x) { _space -= 4; BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_space, 4), x); }
        public void PutInt64(long x) { _space -= 8; BinaryPrimitives.WriteInt64LittleEndian(_buf.AsSpan(_space, 8), x); }

        public int CreateString(string s)
        {
            int utf8Len = Encoding.UTF8.GetByteCount(s);
            Prep(4, utf8Len + 1);
            _buf[--_space] = 0;
            _space -= utf8Len;
            Encoding.UTF8.GetBytes(s.AsSpan(), _buf.AsSpan(_space, utf8Len));
            PutInt32(utf8Len);
            return Offset;
        }

        public void StartVector(int elemSize, int numElems, int alignment)
        {
            _vecCount = numElems;
            Prep(4, elemSize * numElems);
            Prep(alignment, elemSize * numElems);
        }

        public void AddOffsetElement(int off)
        {
            Prep(4, 0);
            PutInt32(Offset - off + 4);
        }

        public int EndVector()
        {
            PutInt32(_vecCount);
            return Offset;
        }

        public void StartTable(int numFields)
        {
            if (_vtable.Length < numFields) _vtable = new int[numFields];
            Array.Clear(_vtable, 0, numFields);
            _vtableSize = numFields;
            _objectStart = Offset;
        }

        public void AddByte(int slot, byte val, bool force = false)
        {
            if (force || val != 0)
            {
                Prep(1, 0);
                PutByte(val);
                _vtable[slot] = Offset;
            }
        }

        public void AddInt16(int slot, short val, bool force = false)
        {
            if (force || val != 0)
            {
                Prep(2, 0);
                PutInt16(val);
                _vtable[slot] = Offset;
            }
        }

        public void AddInt32(int slot, int val, bool force = false)
        {
            if (force || val != 0)
            {
                Prep(4, 0);
                PutInt32(val);
                _vtable[slot] = Offset;
            }
        }

        public void AddInt64(int slot, long val, bool force = false)
        {
            if (force || val != 0)
            {
                Prep(8, 0);
                PutInt64(val);
                _vtable[slot] = Offset;
            }
        }

        public void AddOffset(int slot, int off)
        {
            if (off != 0)
            {
                Prep(4, 0);
                PutInt32(Offset - off + 4);
                _vtable[slot] = Offset;
            }
        }

        public int EndTable()
        {
            Prep(4, 0);
            PutInt32(0); // placeholder for vtable soffset
            int vtableLoc = Offset;

            int existingLen = _vtableSize;
            while (existingLen > 0 && _vtable[existingLen - 1] == 0) existingLen--;

            for (int i = existingLen - 1; i >= 0; i--)
            {
                ushort off = _vtable[i] != 0 ? (ushort)(vtableLoc - _vtable[i]) : (ushort)0;
                PutUInt16(off);
            }

            PutUInt16((ushort)(vtableLoc - _objectStart)); // object byte size
            PutUInt16((ushort)((existingLen + 2) * 2));     // vtable byte size

            int vtableOffset = Offset;
            int tableBufPos = _buf.Length - vtableLoc;
            BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(tableBufPos, 4), vtableOffset - vtableLoc);
            return vtableLoc;
        }

        public void Finish(int rootTableOffset)
        {
            Prep(_minAlign, 4);
            PutInt32(Offset - rootTableOffset + 4);
        }

        public byte[] ToSizedArray()
        {
            int len = _buf.Length - _space;
            byte[] res = GC.AllocateUninitializedArray<byte>(len);
            Buffer.BlockCopy(_buf, _space, res, 0, len);
            return res;
        }
    }

    private readonly ref struct FlatBufferReader
    {
        public readonly ReadOnlySpan<byte> Span;

        public FlatBufferReader(ReadOnlySpan<byte> span) => Span = span;

        public int GetRootTableOffset()
        {
            if (Span.Length < 4) throw new InvalidDataException("Truncated FlatBuffer root offset.");
            int root = BinaryPrimitives.ReadInt32LittleEndian(Span[..4]);
            if (root < 4 || root >= Span.Length) throw new InvalidDataException("Invalid FlatBuffer root offset.");
            return root;
        }

        private void EnsureRange(int offset, int count, string label)
        {
            if (offset < 0 || count < 0 || offset > Span.Length || count > Span.Length - offset)
            {
                throw new InvalidDataException($"FlatBuffer {label} out of bounds (offset={offset}, count={count}, length={Span.Length}).");
            }
        }

        public int Indirect(int offsetPos)
        {
            EnsureRange(offsetPos, 4, "indirect offset");
            int rel = BinaryPrimitives.ReadInt32LittleEndian(Span.Slice(offsetPos, 4));
            long target = (long)offsetPos + rel;
            if (rel <= 0 || target < 0 || target >= Span.Length)
            {
                throw new InvalidDataException($"Invalid FlatBuffer indirect offset ({rel} at {offsetPos}).");
            }
            return (int)target;
        }

        public int GetFieldOffset(int tablePos, int slot)
        {
            if (slot < 0) throw new InvalidDataException($"Negative FlatBuffer slot {slot}.");
            EnsureRange(tablePos, 4, "table header");
            int vtableSoffset = BinaryPrimitives.ReadInt32LittleEndian(Span.Slice(tablePos, 4));
            long vtablePos64 = (long)tablePos - vtableSoffset;
            if (vtablePos64 < 0 || vtablePos64 > Span.Length - 4)
            {
                throw new InvalidDataException($"Invalid FlatBuffer vtable offset (tablePos={tablePos}, soffset={vtableSoffset}).");
            }
            int vtablePos = (int)vtablePos64;
            ushort vtableLen = BinaryPrimitives.ReadUInt16LittleEndian(Span.Slice(vtablePos, 2));
            if (vtableLen < 4 || vtablePos > Span.Length - vtableLen)
            {
                throw new InvalidDataException($"Invalid FlatBuffer vtable length ({vtableLen} at {vtablePos}).");
            }
            int entryPos = 4 + slot * 2;
            if (entryPos + 2 > vtableLen) return 0;
            ushort fieldRel = BinaryPrimitives.ReadUInt16LittleEndian(Span.Slice(vtablePos + entryPos, 2));
            if (fieldRel == 0) return 0;
            long fieldPos = (long)tablePos + fieldRel;
            if (fieldPos >= Span.Length)
            {
                throw new InvalidDataException($"FlatBuffer field offset ({fieldPos}) exceeds buffer length ({Span.Length}).");
            }
            return (int)fieldPos;
        }

        public byte GetFieldByte(int tablePos, int slot, byte defaultVal)
        {
            int off = GetFieldOffset(tablePos, slot);
            if (off == 0) return defaultVal;
            EnsureRange(off, 1, "byte field");
            return Span[off];
        }

        public short GetFieldInt16(int tablePos, int slot, short defaultVal)
        {
            int off = GetFieldOffset(tablePos, slot);
            if (off == 0) return defaultVal;
            EnsureRange(off, 2, "int16 field");
            return BinaryPrimitives.ReadInt16LittleEndian(Span.Slice(off, 2));
        }

        public int GetFieldInt32(int tablePos, int slot, int defaultVal)
        {
            int off = GetFieldOffset(tablePos, slot);
            if (off == 0) return defaultVal;
            EnsureRange(off, 4, "int32 field");
            return BinaryPrimitives.ReadInt32LittleEndian(Span.Slice(off, 4));
        }

        public long GetFieldInt64(int tablePos, int slot, long defaultVal)
        {
            int off = GetFieldOffset(tablePos, slot);
            if (off == 0) return defaultVal;
            EnsureRange(off, 8, "int64 field");
            return BinaryPrimitives.ReadInt64LittleEndian(Span.Slice(off, 8));
        }

        public string? GetFieldString(int tablePos, int slot)
        {
            int off = GetFieldOffset(tablePos, slot);
            if (off == 0) return null;
            int strPos = Indirect(off);
            EnsureRange(strPos, 4, "string length");
            int len = BinaryPrimitives.ReadInt32LittleEndian(Span.Slice(strPos, 4));
            if (len < 0) throw new InvalidDataException($"Negative FlatBuffer string length ({len}).");
            EnsureRange(strPos + 4, len, "string data");
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(Span.Slice(strPos + 4, len));
        }

        public int GetVectorLength(int vecStart)
        {
            EnsureRange(vecStart, 4, "vector length");
            int len = BinaryPrimitives.ReadInt32LittleEndian(Span.Slice(vecStart, 4));
            if (len < 0 || len > MaxVectorLength)
            {
                throw new InvalidDataException($"Invalid FlatBuffer vector length ({len}).");
            }
            return len;
        }

        public int GetVectorTableElement(int vecStart, int index)
        {
            long elemOffPos = (long)vecStart + 4L + (long)index * 4L;
            if (index < 0 || elemOffPos > Span.Length - 4)
            {
                throw new InvalidDataException($"FlatBuffer vector element index {index} out of bounds.");
            }
            return Indirect((int)elemOffPos);
        }
    }
}
