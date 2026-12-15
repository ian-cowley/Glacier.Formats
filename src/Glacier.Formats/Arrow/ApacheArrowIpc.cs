namespace Glacier.Formats.Arrow;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Glacier.Formats.Parquet;

/// <summary>
/// Pure C# zero-reflection writer for standard Apache Arrow FlatBuffers IPC Stream and <c>ARROW1</c> File formats,
/// supporting per-buffer <c>LZ4_FRAME</c> and <c>ZSTD</c> <c>BodyCompression</c> and nested <c>Struct</c>/<c>List</c>/<c>Map</c> types.
/// </summary>
public static class ApacheArrowIpcWriter
{
    private static ReadOnlySpan<byte> FileMagic => "ARROW1"u8;

    /// <summary>Writes <paramref name="batches"/> as an Apache Arrow IPC stream to <paramref name="stream"/>.</summary>
    public static void WriteStream(Stream stream, ArrowSchema schema, IReadOnlyList<ArrowRecordBatch> batches, ArrowIpcOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(batches);

        WriteSchemaMessage(stream, schema);
        for (int i = 0; i < batches.Count; i++)
        {
            WriteRecordBatchMessage(stream, batches[i], options);
        }
        WriteEndOfStream(stream);
        stream.Flush();
    }

    /// <summary>Serializes <paramref name="batches"/> to an Apache Arrow <c>ARROW1</c> IPC file byte array.</summary>
    public static byte[] WriteFileToBytes(ArrowSchema schema, IReadOnlyList<ArrowRecordBatch> batches, ArrowIpcOptions? options = null)
    {
        using var ms = new MemoryStream();
        WriteFile(ms, schema, batches, options);
        return ms.ToArray();
    }

    /// <summary>Writes <paramref name="batches"/> as an Apache Arrow <c>ARROW1</c> random-access file to <paramref name="filePath"/>.</summary>
    public static void WriteFile(string filePath, ArrowSchema schema, IReadOnlyList<ArrowRecordBatch> batches, ArrowIpcOptions? options = null)
    {
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteFile(fs, schema, batches, options);
    }

    /// <summary>Writes <paramref name="batches"/> as an Apache Arrow <c>ARROW1</c> random-access file to <paramref name="stream"/>.</summary>
    public static void WriteFile(Stream stream, ArrowSchema schema, IReadOnlyList<ArrowRecordBatch> batches, ArrowIpcOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(batches);

        Span<byte> header = stackalloc byte[8];
        header.Clear();
        FileMagic.CopyTo(header);
        stream.Write(header);

        WriteSchemaMessage(stream, schema);

        var blocks = new List<(long Offset, int MetaLen, long BodyLen)>(batches.Count);
        for (int i = 0; i < batches.Count; i++)
        {
            long offset = stream.Position;
            (int metaLen, long bodyLen) = WriteRecordBatchMessage(stream, batches[i], options);
            blocks.Add((offset, metaLen, bodyLen));
        }
        WriteEndOfStream(stream);

        byte[] footerBytes = ArrowFlatBuffers.BuildFooter(schema, blocks);
        stream.Write(footerBytes);

        Span<byte> footerLen = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(footerLen, footerBytes.Length);
        stream.Write(footerLen);
        stream.Write(FileMagic);
        stream.Flush();
    }

    private static void WriteSchemaMessage(Stream stream, ArrowSchema schema)
    {
        byte[] meta = ArrowFlatBuffers.BuildSchemaMessage(schema);
        WriteMessageFrame(stream, meta, bodyLen: 0);
    }

    private static (int MetaLen, long BodyLen) WriteRecordBatchMessage(Stream stream, ArrowRecordBatch batch, ArrowIpcOptions? options)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var nodes = new List<ArrowFieldNode>(batch.ColumnCount);
        var rawSlices = new List<ReadOnlyMemory<byte>>(batch.ColumnCount * 3);

        for (int i = 0; i < batch.ColumnCount; i++)
        {
            CollectNodesAndBuffers(batch.Columns[i], nodes, rawSlices);
        }

        bool compressed = options != null && options.Compression != ArrowIpcCompressionCodec.None;
        var bufferDescriptors = new ArrowBuffer[rawSlices.Count];
        var preparedBuffers = compressed ? new (byte[]? Rented, int Length)[rawSlices.Count] : null;
        long bodyPos = 0;

        try
        {
            for (int i = 0; i < rawSlices.Count; i++)
            {
                ReadOnlyMemory<byte> raw = rawSlices[i];
                if (raw.IsEmpty)
                {
                    bufferDescriptors[i] = new ArrowBuffer(bodyPos, 0);
                    continue;
                }

                if (!compressed)
                {
                    bufferDescriptors[i] = new ArrowBuffer(bodyPos, raw.Length);
                    bodyPos = checked(bodyPos + Align8(raw.Length));
                }
                else
                {
                    int len = ArrowBufferCompression.CompressWithArrowPrefix(raw.Span, options!, out byte[]? rented, out _);
                    preparedBuffers![i] = (rented, len);
                    bufferDescriptors[i] = new ArrowBuffer(bodyPos, len);
                    bodyPos = checked(bodyPos + Align8(len));
                }
            }

            byte[] meta = ArrowFlatBuffers.BuildRecordBatchMessage(
                batch.RowCount,
                nodes,
                bufferDescriptors,
                compressed ? options!.Compression : ArrowIpcCompressionCodec.None,
                bodyPos);

            int fullMetaLen = WriteMessageFrame(stream, meta, bodyPos);

            Span<byte> zeros = stackalloc byte[8];
            zeros.Clear();

            for (int i = 0; i < rawSlices.Count; i++)
            {
                if (rawSlices[i].IsEmpty) continue;
                ReadOnlySpan<byte> span = compressed
                    ? preparedBuffers![i].Rented!.AsSpan(0, preparedBuffers[i].Length)
                    : rawSlices[i].Span;
                stream.Write(span);
                int pad = (8 - (span.Length % 8)) % 8;
                if (pad > 0) stream.Write(zeros[..pad]);
            }

            return (fullMetaLen, bodyPos);
        }
        finally
        {
            if (preparedBuffers != null)
            {
                for (int i = 0; i < preparedBuffers.Length; i++)
                {
                    if (preparedBuffers[i].Rented != null) ArrayPool<byte>.Shared.Return(preparedBuffers[i].Rented!);
                }
            }
        }
    }

    private static void CollectNodesAndBuffers(ArrowColumn col, List<ArrowFieldNode> nodes, List<ReadOnlyMemory<byte>> buffers)
    {
        nodes.Add(new ArrowFieldNode(col.Length, col.NullCount));
        buffers.Add(col.NullCount > 0 ? col.NullBitmap : ReadOnlyMemory<byte>.Empty);

        switch (col.Field.DataType.Id)
        {
            case ArrowTypeId.Null:
                buffers.RemoveAt(buffers.Count - 1);
                break;

            case ArrowTypeId.Struct:
                for (int c = 0; c < col.Children.Count; c++)
                {
                    CollectNodesAndBuffers(col.Children[c], nodes, buffers);
                }
                break;

            case ArrowTypeId.List:
            case ArrowTypeId.Map:
                buffers.Add(col.OffsetsBuffer);
                for (int c = 0; c < col.Children.Count; c++)
                {
                    CollectNodesAndBuffers(col.Children[c], nodes, buffers);
                }
                break;

            case ArrowTypeId.Utf8:
            case ArrowTypeId.Binary:
            case ArrowTypeId.LargeUtf8:
            case ArrowTypeId.LargeBinary:
                buffers.Add(col.OffsetsBuffer);
                buffers.Add(col.DataBuffer);
                break;

            default:
                buffers.Add(col.DataBuffer);
                break;
        }
    }

    private static int WriteMessageFrame(Stream stream, ReadOnlySpan<byte> flatBufferMeta, long bodyLen)
    {
        int pad = (8 - (flatBufferMeta.Length % 8)) % 8;
        int paddedMeta = checked(flatBufferMeta.Length + pad);

        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[..4], ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.Slice(4, 4), paddedMeta);
        stream.Write(prefix);
        stream.Write(flatBufferMeta);
        if (pad > 0)
        {
            Span<byte> zeros = stackalloc byte[8];
            zeros.Clear();
            stream.Write(zeros[..pad]);
        }
        return checked(8 + paddedMeta);
    }

    private static void WriteEndOfStream(Stream stream)
    {
        Span<byte> eos = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(eos[..4], ArrowIpcParser.ContinuationMarker);
        BinaryPrimitives.WriteInt32LittleEndian(eos.Slice(4, 4), 0);
        stream.Write(eos);
    }

    private static long Align8(long val) => (val + 7L) & ~7L;
}

/// <summary>
/// Pure C# zero-reflection reader for standard Apache Arrow FlatBuffers IPC Stream and <c>ARROW1</c> File formats,
/// supporting <c>LZ4_FRAME</c> / <c>ZSTD</c> <c>BodyCompression</c>, <c>DictionaryBatch</c>, and nested <c>Struct</c>/<c>List</c>/<c>Map</c> types.
/// </summary>
public static class ApacheArrowIpcReader
{
    private static ReadOnlySpan<byte> FileMagic => "ARROW1"u8;

    /// <summary>Reads all record batches from an Apache Arrow IPC stream or <c>ARROW1</c> file on disk.</summary>
    public static IReadOnlyList<ArrowRecordBatch> ReadFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(fs);
    }

    /// <summary>Reads all record batches from an in-memory Apache Arrow IPC stream or <c>ARROW1</c> file buffer.</summary>
    public static IReadOnlyList<ArrowRecordBatch> ReadBytes(ReadOnlyMemory<byte> bytes)
    {
        using var ms = new ReadOnlyMemoryStream(bytes);
        return Read(ms);
    }

    /// <summary>Reads all record batches from an Apache Arrow IPC stream or <c>ARROW1</c> file stream.</summary>
    public static IReadOnlyList<ArrowRecordBatch> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (stream.CanSeek && stream.Length >= 16)
        {
            long startPos = stream.Position;
            Span<byte> magicProbe = stackalloc byte[8];
            stream.ReadExactly(magicProbe);
            if (magicProbe[..6].SequenceEqual(FileMagic))
            {
                return ReadArrowFile(stream);
            }
            stream.Position = startPos;
        }

        return ReadArrowStream(stream);
    }

    private static IReadOnlyList<ArrowRecordBatch> ReadArrowFile(Stream stream)
    {
        // Note: stream is positioned at offset 8 right after "ARROW1\0\0"
        stream.Seek(-10, SeekOrigin.End);
        Span<byte> trailer = stackalloc byte[10];
        stream.ReadExactly(trailer);
        if (!trailer[4..10].SequenceEqual(FileMagic))
        {
            throw new InvalidDataException("Invalid Apache Arrow file footer magic 'ARROW1'.");
        }

        int footerLen = BinaryPrimitives.ReadInt32LittleEndian(trailer[..4]);
        long footerPos = stream.Length - 10 - footerLen;
        if (footerPos < 8 || footerLen <= 0)
        {
            throw new InvalidDataException($"Invalid Apache Arrow footer length {footerLen}.");
        }

        stream.Seek(footerPos, SeekOrigin.Begin);
        byte[] footerBytes = ArrayPool<byte>.Shared.Rent(footerLen);
        ArrowFlatBuffers.ParsedFooter footer;
        try
        {
            Span<byte> fSpan = footerBytes.AsSpan(0, footerLen);
            stream.ReadExactly(fSpan);
            footer = ArrowFlatBuffers.ParseFooter(fSpan);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(footerBytes);
        }

        var dictionaries = new Dictionary<long, ArrowColumn>();
        for (int i = 0; i < footer.DictionaryBlocks.Count; i++)
        {
            var blk = footer.DictionaryBlocks[i];
            stream.Seek(blk.Offset, SeekOrigin.Begin);
            ReadNextMessage(stream, footer.Schema, footer.FieldDescriptors, dictionaries, out _);
        }

        var batches = new List<ArrowRecordBatch>(footer.RecordBatchBlocks.Count);
        for (int i = 0; i < footer.RecordBatchBlocks.Count; i++)
        {
            var blk = footer.RecordBatchBlocks[i];
            stream.Seek(blk.Offset, SeekOrigin.Begin);
            if (ReadNextMessage(stream, footer.Schema, footer.FieldDescriptors, dictionaries, out var batch) && batch != null)
            {
                batches.Add(batch);
            }
        }

        return batches;
    }

    private static IReadOnlyList<ArrowRecordBatch> ReadArrowStream(Stream stream)
    {
        ArrowSchema? schema = null;
        List<ArrowFlatBuffers.ParsedFieldMeta>? fieldMetas = null;
        var dictionaries = new Dictionary<long, ArrowColumn>();
        var batches = new List<ArrowRecordBatch>();

        while (TryReadMessageFrame(stream, out byte[]? metaBuf, out int metaLen))
        {
            try
            {
                if (metaBuf == null || metaLen == 0) break; // EOS

                var msg = ArrowFlatBuffers.ParseMessage(metaBuf.AsSpan(0, metaLen));
                if (msg.HeaderType == ArrowFlatBuffers.MessageHeaderSchema)
                {
                    (schema, fieldMetas) = ArrowFlatBuffers.ParseSchema(metaBuf.AsSpan(0, metaLen), msg.HeaderTableOffset);
                }
                else if (msg.HeaderType == ArrowFlatBuffers.MessageHeaderRecordBatch)
                {
                    if (schema == null || fieldMetas == null)
                        throw new InvalidDataException("Apache Arrow IPC RecordBatch arrived before Schema message.");

                    byte[] body = msg.BodyLength > 0 ? ReadExactBytes(stream, checked((int)msg.BodyLength)) : [];
                    var batch = ArrowFlatBuffers.ParseRecordBatchMessage(
                        metaBuf.AsSpan(0, metaLen), msg.HeaderTableOffset, schema, fieldMetas, body, dictionaries);
                    batches.Add(batch);
                }
                else if (msg.HeaderType == ArrowFlatBuffers.MessageHeaderDictionaryBatch)
                {
                    if (schema == null || fieldMetas == null)
                        throw new InvalidDataException("Apache Arrow IPC DictionaryBatch arrived before Schema message.");

                    byte[] body = msg.BodyLength > 0 ? ReadExactBytes(stream, checked((int)msg.BodyLength)) : [];
                    ArrowFlatBuffers.ParseDictionaryBatchMessage(
                        metaBuf.AsSpan(0, metaLen), msg.HeaderTableOffset, fieldMetas, body, dictionaries);
                }
                else if (msg.BodyLength > 0)
                {
                    SkipStreamBytes(stream, msg.BodyLength);
                }
            }
            finally
            {
                if (metaBuf != null) ArrayPool<byte>.Shared.Return(metaBuf);
            }
        }

        return batches;
    }

    private static bool ReadNextMessage(
        Stream stream,
        ArrowSchema schema,
        List<ArrowFlatBuffers.ParsedFieldMeta> fieldMetas,
        Dictionary<long, ArrowColumn> dictionaries,
        out ArrowRecordBatch? batch)
    {
        batch = null;
        if (!TryReadMessageFrame(stream, out byte[]? metaBuf, out int metaLen) || metaBuf == null || metaLen == 0)
        {
            if (metaBuf != null) ArrayPool<byte>.Shared.Return(metaBuf);
            return false;
        }

        try
        {
            var msg = ArrowFlatBuffers.ParseMessage(metaBuf.AsSpan(0, metaLen));
            if (msg.HeaderType == ArrowFlatBuffers.MessageHeaderRecordBatch)
            {
                byte[] body = msg.BodyLength > 0 ? ReadExactBytes(stream, checked((int)msg.BodyLength)) : [];
                batch = ArrowFlatBuffers.ParseRecordBatchMessage(
                    metaBuf.AsSpan(0, metaLen), msg.HeaderTableOffset, schema, fieldMetas, body, dictionaries);
                return true;
            }
            if (msg.HeaderType == ArrowFlatBuffers.MessageHeaderDictionaryBatch)
            {
                byte[] body = msg.BodyLength > 0 ? ReadExactBytes(stream, checked((int)msg.BodyLength)) : [];
                ArrowFlatBuffers.ParseDictionaryBatchMessage(
                    metaBuf.AsSpan(0, metaLen), msg.HeaderTableOffset, fieldMetas, body, dictionaries);
                return true;
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(metaBuf);
        }
    }

    private static bool TryReadMessageFrame(Stream stream, out byte[]? rentedMeta, out int metaLen)
    {
        rentedMeta = null;
        metaLen = 0;

        Span<byte> prefix = stackalloc byte[4];
        int n = stream.Read(prefix);
        if (n == 0) return false;
        if (n < 4) stream.ReadExactly(prefix[n..]);

        uint first = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (first == ArrowIpcParser.ContinuationMarker)
        {
            Span<byte> lenBytes = stackalloc byte[4];
            stream.ReadExactly(lenBytes);
            metaLen = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
        }
        else
        {
            metaLen = checked((int)first);
        }

        if (metaLen == 0) return true;
        if (metaLen < 0 || metaLen > ArrowIpcParser.MaxMetadataLength)
            throw new InvalidDataException($"Invalid Apache Arrow IPC metadata length {metaLen}.");

        rentedMeta = ArrayPool<byte>.Shared.Rent(metaLen);
        stream.ReadExactly(rentedMeta.AsSpan(0, metaLen));
        return true;
    }

    private static byte[] ReadExactBytes(Stream stream, int length)
    {
        byte[] buf = GC.AllocateUninitializedArray<byte>(length);
        stream.ReadExactly(buf);
        return buf;
    }

    private static void SkipStreamBytes(Stream stream, long length)
    {
        if (stream.CanSeek) { stream.Seek(length, SeekOrigin.Current); return; }
        byte[] tmp = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            long left = length;
            while (left > 0)
            {
                int r = stream.Read(tmp, 0, (int)Math.Min(left, tmp.Length));
                if (r == 0) throw new EndOfStreamException();
                left -= r;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }
}
