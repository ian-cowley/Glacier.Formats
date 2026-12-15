using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Glacier.Formats.Arrow;
using Glacier.Formats.Encoding;
using Glacier.Formats.Hashing;
using Glacier.Formats.Parquet;
using Glacier.Formats.Parquet.Encodings;

if (args.Length > 0 && args[0] == "--standalone")
{
    StandaloneBenchmarks.Run();
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(FormatsBenchmarkSuite).Assembly).Run(args);

[MemoryDiagnoser]
public class FormatsBenchmarkSuite
{
    private ArrowRecordBatch _batch100k = null!;
    private byte[] _parquetSnappy = null!;
    private byte[] _parquetZstd = null!;
    private byte[] _parquetLz4Raw = null!;
    private byte[] _compactIpcV1 = null!;
    private byte[] _compactIpcZstd = null!;
    private byte[] _arrowFileZstd = null!;
    private byte[] _payload1Mb = null!;
    private byte[] _snappy1Mb = null!;
    private byte[] _packed5Bit = null!;
    private uint[] _unpacked32 = null!;
    private byte[] _packed21Bit = null!;
    private byte[] _packed45Bit = null!;
    private ulong[] _unpacked64 = null!;
    private byte[] _rawDoubles = null!;
    private byte[] _splitDoubles = null!;
    private ParquetBloomFilter _bloom = null!;

    [GlobalSetup]
    public void Setup()
    {
        const int rows = 100_000;
        var schema = new ArrowSchema([
            new ArrowField("id", ArrowType.Int32, isNullable: false),
            new ArrowField("score", ArrowType.Double, isNullable: false)
        ]);
        int[] ids = new int[rows];
        double[] scores = new double[rows];
        for (int i = 0; i < rows; i++) { ids[i] = i; scores[i] = i * 1.25; }
        _batch100k = new ArrowRecordBatch(schema, rows, [
            new ArrowColumn(schema.GetField(0), rows, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
            new ArrowColumn(schema.GetField(1), rows, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(scores.AsSpan()).ToArray())
        ]);

        _parquetSnappy = ParquetWriter.WriteToBytes(_batch100k, CompressionCodec.Snappy);
        _parquetZstd = ParquetWriter.WriteToBytes(_batch100k, new ParquetWriteOptions { Codec = CompressionCodec.Zstd, PageVersion = ParquetPageVersion.V2, Encoding = ParquetColumnEncodingStrategy.DeltaBinaryPacked });
        _parquetLz4Raw = ParquetWriter.WriteToBytes(_batch100k, new ParquetWriteOptions { Codec = CompressionCodec.Lz4Raw, PageVersion = ParquetPageVersion.V2 });

        using (var ms = new MemoryStream())
        {
            using (var w = new ArrowStreamWriter(ms, leaveOpen: true)) { w.WriteSchema(schema); w.WriteRecordBatch(_batch100k); w.WriteEndOfStream(); }
            _compactIpcV1 = ms.ToArray();
        }
        using (var ms = new MemoryStream())
        {
            using (var w = new ArrowStreamWriter(ms, new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Zstd }, leaveOpen: true)) { w.WriteSchema(schema); w.WriteRecordBatch(_batch100k); w.WriteEndOfStream(); }
            _compactIpcZstd = ms.ToArray();
        }
        _arrowFileZstd = ApacheArrowIpcWriter.WriteFileToBytes(schema, [_batch100k], new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Zstd });

        _payload1Mb = new byte[1024 * 1024];
        for (int i = 0; i < _payload1Mb.Length; i++) _payload1Mb[i] = (byte)(i % 19);
        _snappy1Mb = new byte[SnappyCodec.GetMaxCompressedLength(_payload1Mb.Length)];
        int sLen = SnappyCodec.Compress(_payload1Mb, _snappy1Mb);
        _snappy1Mb = _snappy1Mb.AsSpan(0, sLen).ToArray();

        _packed5Bit = new byte[64 * 1024 * 10];
        _packed21Bit = new byte[62_500 * 42];
        _packed45Bit = new byte[125_000 * 45];
        var rng = new Random(42);
        rng.NextBytes(_packed5Bit);
        rng.NextBytes(_packed21Bit);
        rng.NextBytes(_packed45Bit);
        _unpacked32 = new uint[16];
        _unpacked64 = new ulong[8];

        _rawDoubles = _batch100k.Column(1).DataBuffer.ToArray();
        _splitDoubles = new byte[_rawDoubles.Length];
        ByteStreamSplitCodec.Encode(_rawDoubles, 8, rows, _splitDoubles);

        _bloom = new ParquetBloomFilter(ParquetBloomFilter.OptimalNumBytes(100_000, 0.01));
        for (int i = 0; i < 10_000; i++) _bloom.InsertInt32(i);
    }

    [Benchmark] public byte[] ParquetWrite_Snappy_100k() => ParquetWriter.WriteToBytes(_batch100k, CompressionCodec.Snappy);
    [Benchmark] public ArrowRecordBatch ParquetRead_Snappy_100k() => ParquetReader.ReadBytes(_parquetSnappy);
    [Benchmark] public byte[] ParquetWrite_ZstdV2_Delta_100k() => ParquetWriter.WriteToBytes(_batch100k, new ParquetWriteOptions { Codec = CompressionCodec.Zstd, PageVersion = ParquetPageVersion.V2, Encoding = ParquetColumnEncodingStrategy.DeltaBinaryPacked });
    [Benchmark] public ArrowRecordBatch ParquetRead_ZstdV2_Delta_100k() => ParquetReader.ReadBytes(_parquetZstd);
    [Benchmark] public ArrowRecordBatch ParquetRead_Lz4RawV2_100k() => ParquetReader.ReadBytes(_parquetLz4Raw);
    [Benchmark] public uint Crc32c_1MB() => Crc32c.Compute(_payload1Mb);
    [Benchmark] public ulong XxHash64_1MB() => XxHash64.Compute(_payload1Mb);
    [Benchmark] public bool BloomFilter_Probe() => _bloom.MightContainInt32(4242);
    [Benchmark] public void ByteStreamSplit_Decode_100k_F64() => ByteStreamSplitCodec.Decode(_splitDoubles, 8, 100_000, _rawDoubles);
    [Benchmark] public void FastLanes_Unpack21Bit_1M()
    {
        for (int i = 0; i < 62_500; i++) FastLanesBitUnpacker.Unpack16(_packed21Bit.AsSpan(i * 42), _unpacked32, 21);
    }
    [Benchmark] public void FastLanes_Unpack45Bit64_1M()
    {
        for (int i = 0; i < 125_000; i++) FastLanesBitUnpacker.Unpack8Lanes64(_packed45Bit.AsSpan(i * 45), _unpacked64, 45);
    }
}

internal static class StandaloneBenchmarks
{
    public static void Run()
    {
        var suite = new FormatsBenchmarkSuite();
        suite.Setup();

        Console.WriteLine($"Environment: .NET {Environment.Version}, {RuntimeInformation.ProcessArchitecture}, AVX2={System.Runtime.Intrinsics.X86.Avx2.IsSupported}, AVX512F={System.Runtime.Intrinsics.X86.Avx512F.IsSupported}");
        Measure("ParquetWriter (Snappy, 100k)", 20, () => _ = suite.ParquetWrite_Snappy_100k());
        Measure("ParquetReader (Snappy, 100k)", 20, () => _ = suite.ParquetRead_Snappy_100k());
        Measure("ParquetWriter (Zstd V2+Delta, 100k)", 20, () => _ = suite.ParquetWrite_ZstdV2_Delta_100k());
        Measure("ParquetReader (Zstd V2+Delta, 100k)", 20, () => _ = suite.ParquetRead_ZstdV2_Delta_100k());
        Measure("ParquetReader (Lz4Raw V2, 100k)", 20, () => _ = suite.ParquetRead_Lz4RawV2_100k());
        Measure("ByteStreamSplit Decode (100k F64)", 50, () => suite.ByteStreamSplit_Decode_100k_F64());
        Measure("FastLanes Unpack16 21-bit (1M vals)", 50, () => suite.FastLanes_Unpack21Bit_1M());
        Measure("FastLanes Unpack8_64 45-bit (1M vals)", 50, () => suite.FastLanes_Unpack45Bit64_1M());
        Measure("Crc32c.Compute (1 MB)", 100, () => _ = suite.Crc32c_1MB());
        Measure("XxHash64.Compute (1 MB)", 100, () => _ = suite.XxHash64_1MB());
        Measure("ParquetBloomFilter.MightContain", 10000, () => _ = suite.BloomFilter_Probe(), scaleToNs: true);

        // Additional IPC & Snappy direct probes
        MeasureIpcAndCompression();
    }

    private static void Measure(string name, int iters, Action action, bool scaleToNs = false)
    {
        for (int i = 0; i < Math.Min(5, iters); i++) action();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iters; i++) action();
        sw.Stop();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        double ms = sw.Elapsed.TotalMilliseconds / iters;
        long bytesPerIter = (allocAfter - allocBefore) / iters;
        if (scaleToNs)
        {
            Console.WriteLine($"| {name,-40} | {ms * 1_000_000.0,8:F2} ns | {bytesPerIter,10:N0} B |");
        }
        else
        {
            Console.WriteLine($"| {name,-40} | {ms,8:F3} ms | {bytesPerIter,10:N0} B |");
        }
    }

    private static void MeasureIpcAndCompression()
    {
        const int rows = 100_000;
        var schema = new ArrowSchema([
            new ArrowField("id", ArrowType.Int32, isNullable: false),
            new ArrowField("score", ArrowType.Double, isNullable: false)
        ]);
        int[] ids = new int[rows];
        double[] scores = new double[rows];
        for (int i = 0; i < rows; i++) { ids[i] = i; scores[i] = i * 1.25; }
        var batch = new ArrowRecordBatch(schema, rows, [
            new ArrowColumn(schema.GetField(0), rows, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(ids.AsSpan()).ToArray()),
            new ArrowColumn(schema.GetField(1), rows, 0, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, MemoryMarshal.AsBytes(scores.AsSpan()).ToArray())
        ]);

        byte[] payload1Mb = new byte[1024 * 1024];
        for (int i = 0; i < payload1Mb.Length; i++) payload1Mb[i] = (byte)(i % 19);
        byte[] snappyDst = new byte[SnappyCodec.GetMaxCompressedLength(payload1Mb.Length)];
        int sLen = SnappyCodec.Compress(payload1Mb, snappyDst);
        byte[] decompDst = new byte[payload1Mb.Length];

        Measure("SnappyCodec.Compress (1 MB)", 100, () => _ = SnappyCodec.Compress(payload1Mb, snappyDst));
        Measure("SnappyCodec.Decompress (1 MB)", 100, () => _ = SnappyCodec.Decompress(snappyDst.AsSpan(0, sLen), decompDst));

        using var ipcMs = new MemoryStream(2 * 1024 * 1024);
        Measure("ArrowStreamWriter (IPC v1, 100k)", 50, () =>
        {
            ipcMs.SetLength(0);
            using var w = new ArrowStreamWriter(ipcMs, leaveOpen: true);
            w.WriteSchema(schema);
            w.WriteRecordBatch(batch);
            w.WriteEndOfStream();
        });

        byte[] ipcV1Bytes = ipcMs.ToArray();
        Measure("ArrowStreamReader (IPC v1, 100k)", 50, () =>
        {
            using var r = new ArrowStreamReader(new MemoryStream(ipcV1Bytes, writable: false));
            r.ReadSchema();
            _ = r.ReadNextRecordBatch();
        });

        var lz4Opts = new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Lz4Frame };
        Measure("ArrowStreamWriter (IPC v2 LZ4, 100k)", 30, () =>
        {
            ipcMs.SetLength(0);
            using var w = new ArrowStreamWriter(ipcMs, lz4Opts, leaveOpen: true);
            w.WriteSchema(schema);
            w.WriteRecordBatch(batch);
            w.WriteEndOfStream();
        });

        byte[] arrowFileBytes = ApacheArrowIpcWriter.WriteFileToBytes(schema, [batch], new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Zstd });
        Console.WriteLine($"ARROW1 Zstd 100k file size: {arrowFileBytes.Length:N0} B");
        Measure("ApacheArrowIpcWriter (ARROW1 Zstd, 100k)", 20, () => _ = ApacheArrowIpcWriter.WriteFileToBytes(schema, [batch], new ArrowIpcOptions { Compression = ArrowIpcCompressionCodec.Zstd }));
        Measure("ApacheArrowIpcReader (ARROW1 Zstd, 100k)", 20, () => _ = ApacheArrowIpcReader.ReadBytes(arrowFileBytes));
    }
}
