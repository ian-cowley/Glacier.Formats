namespace Glacier.Formats.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;
using Xunit;

/// <summary>
/// Deterministic regression suite committing the Parquet and Arrow IPC adversarial fuzz payloads
/// from the Phase 1 parser audit (verifying clean InvalidDataException rejection without OOM or hang).
/// </summary>
public sealed class FuzzCorpusRegressionTests
{
    [Fact]
    public void Parquet_TruncatedMagic_ThrowsInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadBytes("PAR"u8.ToArray()));
    }

    [Fact]
    public void Parquet_FooterLengthIntMax_ThrowsInvalidDataException()
    {
        byte[] buf = new byte[12];
        "PAR1"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), int.MaxValue);
        "PAR1"u8.CopyTo(buf.AsSpan(8, 4));

        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadBytes(buf));
    }

    [Fact]
    public void Parquet_FooterLengthNegativeOne_ThrowsInvalidDataException()
    {
        byte[] buf = new byte[12];
        "PAR1"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), -1);
        "PAR1"u8.CopyTo(buf.AsSpan(8, 4));

        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadBytes(buf));
    }

    [Fact]
    public void Parquet_DeeplyNestedThrift2000Groups_ThrowsInvalidDataException()
    {
        byte[] meta = new byte[2000];
        Array.Fill(meta, (byte)0x1C); // Thrift compact struct field
        byte[] buf = new byte[4 + meta.Length + 4 + 4];
        Encoding.ASCII.GetBytes("PAR1").CopyTo(buf, 0);
        meta.CopyTo(buf, 4);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4 + meta.Length, 4), meta.Length);
        Encoding.ASCII.GetBytes("PAR1").CopyTo(buf, 8 + meta.Length);

        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadBytes(buf));
    }

    [Fact]
    public void ArrowIpc_ContinuationWithIntMaxMetadataLength_ThrowsInvalidDataException()
    {
        byte[] buf = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0xFFFFFFFFu);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), int.MaxValue);

        Assert.Throws<InvalidDataException>(() => ArrowStreamReader.ReadSchema(buf, out _));
    }

    [Fact]
    public void ArrowIpc_TruncatedTwoByteBuffer_ThrowsInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() => ArrowStreamReader.ReadSchema(new byte[] { 0xFF, 0xFF }, out _));
    }

    [Fact]
    public void ArrowIpc_HugeFlatBuffersVector_ThrowsInvalidDataException()
    {
        byte[] fb = new byte[28];
        BinaryPrimitives.WriteInt32LittleEndian(fb.AsSpan(0, 4), 12);          // root table at 12
        BinaryPrimitives.WriteUInt16LittleEndian(fb.AsSpan(4, 2), 6);          // vtable size
        BinaryPrimitives.WriteUInt16LittleEndian(fb.AsSpan(6, 2), 8);          // table size
        BinaryPrimitives.WriteUInt16LittleEndian(fb.AsSpan(8, 2), 4);          // field 0 at table+4 (pos 16)
        BinaryPrimitives.WriteInt32LittleEndian(fb.AsSpan(12, 4), 8);          // soffset to vtable (12-8=4)
        BinaryPrimitives.WriteInt32LittleEndian(fb.AsSpan(16, 4), 4);          // uoffset to vector (16+4=20)
        BinaryPrimitives.WriteInt32LittleEndian(fb.AsSpan(20, 4), 0x7FFFFFFF); // huge vec len

        byte[] ipc = new byte[8 + fb.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(ipc.AsSpan(0, 4), 0xFFFFFFFFu);
        BinaryPrimitives.WriteInt32LittleEndian(ipc.AsSpan(4, 4), fb.Length);
        fb.CopyTo(ipc, 8);

        Assert.Throws<InvalidDataException>(() => ArrowStreamReader.ReadSchema(ipc, out _));
    }

    [Fact]
    public void Parquet_NegativeSchemaNumChildren_ThrowsInvalidDataException()
    {
        var rootNeg = new[] { new SchemaElement { Name = "schema", NumChildren = -1 } };
        Assert.Throws<InvalidDataException>(() => ParquetSchemaTree.FromFileMetaData(rootNeg));

        var childNeg = new[]
        {
            new SchemaElement { Name = "schema", NumChildren = 1 },
            new SchemaElement { Name = "grp", NumChildren = -5 }
        };
        Assert.Throws<InvalidDataException>(() => ParquetSchemaTree.FromFileMetaData(childNeg));

        // Exact libFuzzer crash payload from PR #35 CI run 50875896388.
        byte[] fuzzCrash = Convert.FromBase64String("UEFSMRwcHBwcHBwBAAAAHBweojwcHBwcHBwBJlVVVVVXAAAAAAAAACNVVVUQAAAAAAAcAFBRUhzdHBwgAAAAUEFSMQ==");
        Assert.Throws<InvalidDataException>(() => ParquetReader.ReadBytes(fuzzCrash));
    }
}
