namespace Glacier.Formats.Arrow;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// Streaming writer for Glacier Compact Columnar IPC v1/v2
/// (Arrow-inspired columnar buffers with compact 8-byte continuation prefix + 16-byte header + 36-byte descriptor framing;
/// supports optional v2 per-buffer <c>LZ4_FRAME</c> / <c>ZSTD</c> compression and nested <c>Struct</c>/<c>List</c>/<c>Map</c> schemas).
/// Guarantees zero heap allocations on the uncompressed flat <see cref="WriteRecordBatch(ArrowRecordBatch)"/> hot path.
/// </summary>
public sealed class ArrowStreamWriter : IDisposable
{
    internal const byte FlagCompressedBody = 0x01;
    internal const byte FlagExtendedMetadata = 0x02;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly ArrowIpcOptions? _options;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new <see cref="ArrowStreamWriter"/> writing uncompressed v1 frames to <paramref name="stream"/>.
    /// </summary>
    /// <param name="stream">The writable destination stream.</param>
    /// <param name="leaveOpen"><c>true</c> to leave <paramref name="stream"/> open upon disposal.</param>
    public ArrowStreamWriter(Stream stream, bool leaveOpen = false)
        : this(stream, options: null, leaveOpen)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="ArrowStreamWriter"/> with v2 compression options.
    /// </summary>
    /// <param name="stream">The writable destination stream.</param>
    /// <param name="options">Optional compression configuration (<c>null</c> writes v1 uncompressed frames).</param>
    /// <param name="leaveOpen"><c>true</c> to leave <paramref name="stream"/> open upon disposal.</param>
    public ArrowStreamWriter(Stream stream, ArrowIpcOptions? options, bool leaveOpen = false)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _options = options;
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Writes a Glacier Compact Columnar IPC <see cref="ArrowSchema"/> message to the underlying stream.
    /// </summary>
    public void WriteSchema(ArrowSchema schema)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ArgumentNullException.ThrowIfNull(schema);

        bool extended = SchemaRequiresV2(schema);
        int payloadSize = extended ? ComputeExtendedSchemaPayloadSize(schema) : ComputeSchemaPayloadSize(schema);
        byte[]? rented = null;
        Span<byte> payload = payloadSize <= 1024
            ? stackalloc byte[payloadSize]
            : (rented = ArrayPool<byte>.Shared.Rent(payloadSize)).AsSpan(0, payloadSize);

        try
        {
            if (extended)
            {
                EncodeExtendedSchemaPayload(schema, payload);
                WriteFrame(ArrowMessageType.Schema, FlagExtendedMetadata, 0, payload, ReadOnlySpan<byte>.Empty);
            }
            else
            {
                EncodeSchemaPayload(schema, payload);
                WriteFrame(ArrowMessageType.Schema, 0, 0, payload, ReadOnlySpan<byte>.Empty);
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Writes a Glacier Compact Columnar IPC <see cref="ArrowSchema"/> message into <paramref name="writer"/>.
    /// </summary>
    public static void WriteSchema(IBufferWriter<byte> writer, ArrowSchema schema)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(schema);

        bool extended = SchemaRequiresV2(schema);
        int payloadSize = extended ? ComputeExtendedSchemaPayloadSize(schema) : ComputeSchemaPayloadSize(schema);
        byte[]? rented = null;
        Span<byte> payload = payloadSize <= 1024
            ? stackalloc byte[payloadSize]
            : (rented = ArrayPool<byte>.Shared.Rent(payloadSize)).AsSpan(0, payloadSize);

        try
        {
            if (extended)
            {
                EncodeExtendedSchemaPayload(schema, payload);
                WriteFrameToBufferWriter(writer, ArrowMessageType.Schema, FlagExtendedMetadata, 0, payload, 0);
            }
            else
            {
                EncodeSchemaPayload(schema, payload);
                WriteFrameToBufferWriter(writer, ArrowMessageType.Schema, 0, 0, payload, 0);
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Writes an <see cref="ArrowRecordBatch"/> directly to the underlying stream (zero heap allocation when uncompressed).
    /// </summary>
    public void WriteRecordBatch(ArrowRecordBatch batch)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ArgumentNullException.ThrowIfNull(batch);

        bool useCompression = _options != null && _options.Compression != ArrowIpcCompressionCodec.None;
        bool hasNested = HasNestedColumns(batch);

        if (!useCompression && !hasNested)
        {
            WriteFlatUncompressedRecordBatch(batch);
            return;
        }

        WriteExtendedOrCompressedRecordBatch(batch, useCompression, hasNested);
    }

    private void WriteFlatUncompressedRecordBatch(ArrowRecordBatch batch)
    {
        int colCount = batch.Columns.Count;
        int metaSize = checked(8 + (colCount * ArrowColumnDescriptor.Size));
        byte[]? rented = null;
        Span<byte> metaPayload = metaSize <= 1024
            ? stackalloc byte[metaSize]
            : (rented = ArrayPool<byte>.Shared.Rent(metaSize)).AsSpan(0, metaSize);

        try
        {
            long totalBodyLength = EncodeRecordBatchMetadata(batch, metaPayload);

            const int metaHeaderLen = 16;
            int totalMetaLen = checked(metaHeaderLen + metaSize);

            Span<byte> frameHeader = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(frameHeader[..4], ArrowIpcParser.ContinuationMarker);
            BinaryPrimitives.WriteInt32LittleEndian(frameHeader.Slice(4, 4), totalMetaLen);
            _stream.Write(frameHeader);

            Span<byte> metaHeader = stackalloc byte[metaHeaderLen];
            metaHeader[0] = (byte)ArrowMessageType.RecordBatch;
            metaHeader[1] = 0;
            metaHeader[2] = 0;
            metaHeader[3] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(metaHeader.Slice(4, 8), totalBodyLength);
            BinaryPrimitives.WriteInt32LittleEndian(metaHeader.Slice(12, 4), metaSize);
            _stream.Write(metaHeader);

            _stream.Write(metaPayload);

            int metaPad = (8 - (totalMetaLen % 8)) % 8;
            Span<byte> zeros = stackalloc byte[8];
            zeros.Clear();
            if (metaPad > 0) _stream.Write(zeros[..metaPad]);

            for (int i = 0; i < colCount; i++)
            {
                var col = batch.Columns[i];

                if (col.Field.IsNullable && !col.NullBitmap.IsEmpty)
                {
                    _stream.Write(col.NullBitmap.Span);
                    int pad = (8 - (col.NullBitmap.Length % 8)) % 8;
                    if (pad > 0) _stream.Write(zeros[..pad]);
                }

                if (!col.OffsetsBuffer.IsEmpty)
                {
                    _stream.Write(col.OffsetsBuffer.Span);
                    int pad = (8 - (col.OffsetsBuffer.Length % 8)) % 8;
                    if (pad > 0) _stream.Write(zeros[..pad]);
                }

                if (!col.DataBuffer.IsEmpty)
                {
                    _stream.Write(col.DataBuffer.Span);
                    int pad = (8 - (col.DataBuffer.Length % 8)) % 8;
                    if (pad > 0) _stream.Write(zeros[..pad]);
                }
            }

            _stream.Flush();
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private readonly struct PreparedSlice
    {
        public byte[]? Rented { get; init; }
        public int Length { get; init; }
    }

    private void WriteExtendedOrCompressedRecordBatch(ArrowRecordBatch batch, bool useCompression, bool hasNested)
    {
        var flatCols = new List<ArrowColumn>(batch.Columns.Count);
        for (int i = 0; i < batch.Columns.Count; i++) FlattenColumnPreOrder(batch.Columns[i], flatCols);

        int nodeCount = flatCols.Count;
        int metaSize = checked(8 + nodeCount * ArrowColumnDescriptor.Size);
        byte[] metaBuf = ArrayPool<byte>.Shared.Rent(metaSize);
        var slices = new List<PreparedSlice>(nodeCount * 3);

        try
        {
            Span<byte> metaPayload = metaBuf.AsSpan(0, metaSize);
            BinaryPrimitives.WriteInt32LittleEndian(metaPayload[..4], batch.RowCount);
            BinaryPrimitives.WriteInt32LittleEndian(metaPayload.Slice(4, 4), nodeCount);

            long currentBodyOffset = 0;
            for (int i = 0; i < nodeCount; i++)
            {
                var col = flatCols[i];

                int nullOffset = 0, nullLen = 0;
                if (col.Field.IsNullable && !col.NullBitmap.IsEmpty)
                {
                    nullOffset = checked((int)currentBodyOffset);
                    nullLen = PrepareSlice(col.NullBitmap.Span, useCompression, slices);
                    currentBodyOffset = checked(currentBodyOffset + Align8(nullLen));
                }

                int offOffset = 0, offLen = 0;
                if (!col.OffsetsBuffer.IsEmpty)
                {
                    offOffset = checked((int)currentBodyOffset);
                    offLen = PrepareSlice(col.OffsetsBuffer.Span, useCompression, slices);
                    currentBodyOffset = checked(currentBodyOffset + Align8(offLen));
                }

                int dataOffset = 0, dataLen = 0;
                if (!col.DataBuffer.IsEmpty)
                {
                    dataOffset = checked((int)currentBodyOffset);
                    dataLen = PrepareSlice(col.DataBuffer.Span, useCompression, slices);
                    currentBodyOffset = checked(currentBodyOffset + Align8(dataLen));
                }

                var desc = new ArrowColumnDescriptor(i, col.Length, col.NullCount, nullOffset, nullLen, offOffset, offLen, dataOffset, dataLen);
                desc.WriteTo(metaPayload.Slice(8 + i * ArrowColumnDescriptor.Size, ArrowColumnDescriptor.Size));
            }

            byte flags = (byte)((useCompression ? FlagCompressedBody : 0) | (hasNested ? FlagExtendedMetadata : 0));
            byte codecByte = useCompression ? (byte)_options!.Compression : (byte)0;

            const int metaHeaderLen = 16;
            int totalMetaLen = checked(metaHeaderLen + metaSize);

            Span<byte> frameHeader = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(frameHeader[..4], ArrowIpcParser.ContinuationMarker);
            BinaryPrimitives.WriteInt32LittleEndian(frameHeader.Slice(4, 4), totalMetaLen);
            _stream.Write(frameHeader);

            Span<byte> metaHeader = stackalloc byte[metaHeaderLen];
            metaHeader[0] = (byte)ArrowMessageType.RecordBatch;
            metaHeader[1] = flags;
            metaHeader[2] = codecByte;
            metaHeader[3] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(metaHeader.Slice(4, 8), currentBodyOffset);
            BinaryPrimitives.WriteInt32LittleEndian(metaHeader.Slice(12, 4), metaSize);
            _stream.Write(metaHeader);
            _stream.Write(metaPayload);

            Span<byte> zeros = stackalloc byte[8];
            zeros.Clear();
            int metaPad = (8 - (totalMetaLen % 8)) % 8;
            if (metaPad > 0) _stream.Write(zeros[..metaPad]);

            if (!useCompression)
            {
                for (int i = 0; i < nodeCount; i++)
                {
                    var col = flatCols[i];
                    if (col.Field.IsNullable && !col.NullBitmap.IsEmpty) WritePaddedSpan(_stream, col.NullBitmap.Span, zeros);
                    if (!col.OffsetsBuffer.IsEmpty) WritePaddedSpan(_stream, col.OffsetsBuffer.Span, zeros);
                    if (!col.DataBuffer.IsEmpty) WritePaddedSpan(_stream, col.DataBuffer.Span, zeros);
                }
            }
            else
            {
                for (int s = 0; s < slices.Count; s++)
                {
                    var sl = slices[s];
                    if (sl.Rented != null)
                    {
                        WritePaddedSpan(_stream, sl.Rented.AsSpan(0, sl.Length), zeros);
                    }
                }
            }

            _stream.Flush();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(metaBuf);
            for (int s = 0; s < slices.Count; s++)
            {
                if (slices[s].Rented != null) ArrayPool<byte>.Shared.Return(slices[s].Rented!);
            }
        }
    }

    private int PrepareSlice(ReadOnlySpan<byte> raw, bool useCompression, List<PreparedSlice> slices)
    {
        if (!useCompression)
        {
            return raw.Length;
        }

        int len = ArrowBufferCompression.CompressWithArrowPrefix(raw, _options!, out byte[]? rented, out _);
        slices.Add(new PreparedSlice { Rented = rented, Length = len });
        return len;
    }

    private static void WritePaddedSpan(Stream stream, ReadOnlySpan<byte> data, ReadOnlySpan<byte> zeros)
    {
        stream.Write(data);
        int pad = (8 - (data.Length % 8)) % 8;
        if (pad > 0) stream.Write(zeros[..pad]);
    }

    private static int Align8(int length) => (length + 7) & ~7;

    /// <summary>
    /// Writes an <see cref="ArrowRecordBatch"/> into <paramref name="writer"/>.
    /// </summary>
    public static void WriteRecordBatch(IBufferWriter<byte> writer, ArrowRecordBatch batch)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(batch);

        int colCount = batch.Columns.Count;
        int metaSize = checked(8 + (colCount * ArrowColumnDescriptor.Size));
        byte[]? rented = null;
        Span<byte> metaPayload = metaSize <= 1024
            ? stackalloc byte[metaSize]
            : (rented = ArrayPool<byte>.Shared.Rent(metaSize)).AsSpan(0, metaSize);

        try
        {
            long totalBodyLength = EncodeRecordBatchMetadata(batch, metaPayload);
            WriteFrameToBufferWriter(writer, ArrowMessageType.RecordBatch, 0, 0, metaPayload, totalBodyLength);

            Span<byte> zeros = stackalloc byte[8];
            zeros.Clear();

            for (int i = 0; i < colCount; i++)
            {
                var col = batch.Columns[i];
                if (col.Field.IsNullable && !col.NullBitmap.IsEmpty) WriteBufferAligned(writer, col.NullBitmap.Span, zeros);
                if (!col.OffsetsBuffer.IsEmpty) WriteBufferAligned(writer, col.OffsetsBuffer.Span, zeros);
                if (!col.DataBuffer.IsEmpty) WriteBufferAligned(writer, col.DataBuffer.Span, zeros);
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Writes the 8-byte Glacier Compact Columnar IPC end-of-stream marker.</summary>
    public void WriteEndOfStream()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        Span<byte> eos = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(eos[..4], ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(eos.Slice(4, 4), 0);
        _stream.Write(eos);
        _stream.Flush();
    }

    /// <summary>Writes the 8-byte Glacier Compact Columnar IPC end-of-stream marker into <paramref name="writer"/>.</summary>
    public static void WriteEndOfStream(IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Span<byte> eos = writer.GetSpan(8);
        BinaryPrimitives.WriteUInt32LittleEndian(eos[..4], ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(eos.Slice(4, 4), 0);
        writer.Advance(8);
    }

    private static bool SchemaRequiresV2(ArrowSchema schema)
    {
        for (int i = 0; i < schema.FieldCount; i++)
        {
            var f = schema.GetField(i);
            if (f.Children.Count > 0 || f.FixedByteWidth > 0 || f.DecimalPrecision > 0 || f.DecimalScale > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasNestedColumns(ArrowRecordBatch batch)
    {
        for (int i = 0; i < batch.Columns.Count; i++)
        {
            if (batch.Columns[i].Children.Count > 0) return true;
        }
        return false;
    }

    private static void FlattenColumnPreOrder(ArrowColumn col, List<ArrowColumn> flat)
    {
        flat.Add(col);
        for (int c = 0; c < col.Children.Count; c++)
        {
            FlattenColumnPreOrder(col.Children[c], flat);
        }
    }

    private static int ComputeSchemaPayloadSize(ArrowSchema schema)
    {
        if (schema.FieldCount > ushort.MaxValue)
            throw new ArgumentException($"Schema field count ({schema.FieldCount}) exceeds maximum of {ushort.MaxValue}.", nameof(schema));

        int total = 2;
        for (int i = 0; i < schema.FieldCount; i++)
        {
            var field = schema.GetField(i);
            int nameBytes = Encoding.UTF8.GetByteCount(field.Name);
            if (nameBytes > byte.MaxValue)
                throw new ArgumentException($"Field name '{field.Name}' UTF-8 byte length ({nameBytes}) exceeds maximum of {byte.MaxValue} bytes.", nameof(schema));
            total = checked(total + 1 + nameBytes + 1 + 1);
        }
        return total;
    }

    private static int ComputeExtendedSchemaPayloadSize(ArrowSchema schema)
    {
        int total = 2;
        for (int i = 0; i < schema.FieldCount; i++)
        {
            total = checked(total + ComputeFieldSizeV2(schema.GetField(i)));
        }
        return total;
    }

    private static int ComputeFieldSizeV2(ArrowField field)
    {
        int nameBytes = Encoding.UTF8.GetByteCount(field.Name);
        if (nameBytes > byte.MaxValue)
            throw new ArgumentException($"Field name '{field.Name}' exceeds 255 UTF-8 bytes.");
        int total = 1 + nameBytes + 1 + 1 + 4 + 4 + 4 + 2;
        for (int c = 0; c < field.Children.Count; c++)
        {
            total = checked(total + ComputeFieldSizeV2(field.Children[c]));
        }
        return total;
    }

    private static void EncodeSchemaPayload(ArrowSchema schema, Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination[..2], (ushort)schema.FieldCount);
        int offset = 2;
        for (int i = 0; i < schema.FieldCount; i++)
        {
            var field = schema.GetField(i);
            int nameBytes = Encoding.UTF8.GetBytes(field.Name.AsSpan(), destination.Slice(offset + 1));
            destination[offset] = (byte)nameBytes;
            offset += 1 + nameBytes;
            destination[offset++] = (byte)field.DataType.Id;
            destination[offset++] = field.IsNullable ? (byte)1 : (byte)0;
        }
    }

    private static void EncodeExtendedSchemaPayload(ArrowSchema schema, Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination[..2], (ushort)schema.FieldCount);
        int offset = 2;
        for (int i = 0; i < schema.FieldCount; i++)
        {
            EncodeFieldV2(schema.GetField(i), destination, ref offset);
        }
    }

    private static void EncodeFieldV2(ArrowField field, Span<byte> dst, ref int offset)
    {
        int nameBytes = Encoding.UTF8.GetBytes(field.Name.AsSpan(), dst.Slice(offset + 1));
        dst[offset] = (byte)nameBytes;
        offset += 1 + nameBytes;
        dst[offset++] = (byte)field.DataType.Id;
        dst[offset++] = field.IsNullable ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset, 4), field.FixedByteWidth); offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset, 4), field.DecimalPrecision); offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset, 4), field.DecimalScale); offset += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(offset, 2), (ushort)field.Children.Count); offset += 2;
        for (int c = 0; c < field.Children.Count; c++)
        {
            EncodeFieldV2(field.Children[c], dst, ref offset);
        }
    }

    private static long EncodeRecordBatchMetadata(ArrowRecordBatch batch, Span<byte> metaPayload)
    {
        int colCount = batch.Columns.Count;
        BinaryPrimitives.WriteInt32LittleEndian(metaPayload[..4], batch.RowCount);
        BinaryPrimitives.WriteInt32LittleEndian(metaPayload.Slice(4, 4), colCount);

        long currentBodyOffset = 0;
        for (int i = 0; i < colCount; i++)
        {
            var col = batch.Columns[i];

            int nullOffset = 0, nullLen = 0;
            if (col.Field.IsNullable && !col.NullBitmap.IsEmpty)
            {
                nullOffset = checked((int)currentBodyOffset);
                nullLen = col.NullBitmap.Length;
                currentBodyOffset = checked(currentBodyOffset + Align8(nullLen));
            }

            int offOffset = 0, offLen = 0;
            if (!col.OffsetsBuffer.IsEmpty)
            {
                offOffset = checked((int)currentBodyOffset);
                offLen = col.OffsetsBuffer.Length;
                currentBodyOffset = checked(currentBodyOffset + Align8(offLen));
            }

            int dataOffset = 0, dataLen = 0;
            if (!col.DataBuffer.IsEmpty)
            {
                dataOffset = checked((int)currentBodyOffset);
                dataLen = col.DataBuffer.Length;
                currentBodyOffset = checked(currentBodyOffset + Align8(dataLen));
            }

            var desc = new ArrowColumnDescriptor(i, col.Length, col.NullCount, nullOffset, nullLen, offOffset, offLen, dataOffset, dataLen);
            desc.WriteTo(metaPayload.Slice(8 + (i * ArrowColumnDescriptor.Size), ArrowColumnDescriptor.Size));
        }

        return currentBodyOffset;
    }

    private void WriteFrame(ArrowMessageType type, byte flags, byte codecByte, ReadOnlySpan<byte> metadataPayload, ReadOnlySpan<byte> body)
    {
        const int metaHeaderLen = 16;
        int totalMetaLen = checked(metaHeaderLen + metadataPayload.Length);

        Span<byte> frameHeader = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(frameHeader[..4], ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(frameHeader.Slice(4, 4), totalMetaLen);
        _stream.Write(frameHeader);

        Span<byte> metaHeader = stackalloc byte[metaHeaderLen];
        metaHeader[0] = (byte)type;
        metaHeader[1] = flags;
        metaHeader[2] = codecByte;
        metaHeader[3] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(metaHeader.Slice(4, 8), body.Length);
        BinaryPrimitives.WriteInt32LittleEndian(metaHeader.Slice(12, 4), metadataPayload.Length);
        _stream.Write(metaHeader);

        if (!metadataPayload.IsEmpty) _stream.Write(metadataPayload);

        int pad = (8 - (totalMetaLen % 8)) % 8;
        if (pad > 0)
        {
            Span<byte> zeros = stackalloc byte[8];
            zeros.Clear();
            _stream.Write(zeros[..pad]);
        }

        if (!body.IsEmpty) _stream.Write(body);
        _stream.Flush();
    }

    private static void WriteFrameToBufferWriter(IBufferWriter<byte> writer, ArrowMessageType type, byte flags, byte codecByte, ReadOnlySpan<byte> metadataPayload, long bodyLength)
    {
        const int metaHeaderLen = 16;
        int totalMetaLen = checked(metaHeaderLen + metadataPayload.Length);
        int pad = (8 - (totalMetaLen % 8)) % 8;
        int headerTotal = checked(8 + metaHeaderLen + metadataPayload.Length + pad);

        Span<byte> dst = writer.GetSpan(headerTotal);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[..4], ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(4, 4), totalMetaLen);

        dst[8] = (byte)type;
        dst[9] = flags;
        dst[10] = codecByte;
        dst[11] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(12, 8), bodyLength);
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(20, 4), metadataPayload.Length);

        if (!metadataPayload.IsEmpty) metadataPayload.CopyTo(dst.Slice(24));
        if (pad > 0) dst.Slice(24 + metadataPayload.Length, pad).Clear();

        writer.Advance(headerTotal);
    }

    private static void WriteBufferAligned(IBufferWriter<byte> writer, ReadOnlySpan<byte> data, ReadOnlySpan<byte> zeros)
    {
        int pad = (8 - (data.Length % 8)) % 8;
        Span<byte> dst = writer.GetSpan(checked(data.Length + pad));
        data.CopyTo(dst);
        if (pad > 0) zeros[..pad].CopyTo(dst.Slice(data.Length));
        writer.Advance(data.Length + pad);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_isDisposed)
        {
            _isDisposed = true;
            if (!_leaveOpen) _stream.Dispose();
        }
    }
}
