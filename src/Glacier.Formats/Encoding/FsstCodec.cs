namespace Glacier.Formats.Encoding;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Fast Static Symbol Table (FSST) encoder/decoder for UTF-8 strings and arbitrary byte sequences.
/// Compresses inputs using up to 255 frequent 1–8 byte symbols with escape code <c>0xFF</c>,
/// supporting zero-decompression compressed-domain equality and prefix scans.
/// </summary>
public sealed class FsstCodec
{
    /// <summary>Escape byte introducing a literal raw byte in an FSST-compressed stream.</summary>
    public const byte EscapeCode = 0xFF;

    /// <summary>Maximum number of dictionary symbols supported per FSST table (codes 0..254).</summary>
    public const int MaxSymbols = 255;

    /// <summary>Maximum byte length of a single FSST symbol.</summary>
    public const int MaxSymbolLength = 8;

    private readonly byte[][] _symbols;
    private readonly byte[] _lengths;
    private readonly Dictionary<ulong, byte>[] _lookupByLen;

    /// <summary>Gets the number of active symbols in this table (0..255).</summary>
    public int SymbolCount => _symbols.Length;

    /// <summary>Gets the raw byte sequence for symbol <paramref name="code"/>.</summary>
    public ReadOnlySpan<byte> GetSymbol(byte code)
    {
        if (code >= _symbols.Length)
            throw new ArgumentOutOfRangeException(nameof(code));
        return _symbols[code];
    }

    private FsstCodec(byte[][] symbols)
    {
        _symbols = symbols;
        _lengths = new byte[symbols.Length];
        _lookupByLen = new Dictionary<ulong, byte>[MaxSymbolLength + 1];
        for (int len = 1; len <= MaxSymbolLength; len++)
        {
            _lookupByLen[len] = new Dictionary<ulong, byte>();
        }

        for (int i = 0; i < symbols.Length; i++)
        {
            int len = symbols[i].Length;
            _lengths[i] = (byte)len;
            ulong key = PackKey(symbols[i]);
            _lookupByLen[len].TryAdd(key, (byte)i);
        }
    }

    /// <summary>
    /// Builds an FSST symbol table by selecting up to 255 highest-gain 1–8 byte substrings from <paramref name="samples"/>.
    /// </summary>
    public static FsstCodec Train(IReadOnlyList<byte[]> samples, int maxSymbols = MaxSymbols)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (maxSymbols < 0 || maxSymbols > MaxSymbols)
            throw new ArgumentOutOfRangeException(nameof(maxSymbols));

        if (maxSymbols == 0 || samples.Count == 0)
        {
            return new FsstCodec([]);
        }

        // Score candidate substrings of length 2..8 by gain = count * (len - 1).
        var counts = new Dictionary<(int Len, ulong Key), long>();
        for (int s = 0; s < samples.Count; s++)
        {
            byte[] sample = samples[s];
            int sampleLen = sample.Length;
            for (int pos = 0; pos < sampleLen; pos++)
            {
                int maxLen = Math.Min(MaxSymbolLength, sampleLen - pos);
                ulong key = 0;
                for (int len = 1; len <= maxLen; len++)
                {
                    key |= (ulong)sample[pos + len - 1] << ((len - 1) * 8);
                    if (len >= 2)
                    {
                        var token = (len, key);
                        counts[token] = counts.GetValueOrDefault(token) + 1;
                    }
                }
            }
        }

        // Pick top symbols greedily by estimated byte savings.
        var picked = counts
            .Where(kvp => kvp.Value >= 2)
            .OrderByDescending(kvp => kvp.Value * (kvp.Key.Len - 1))
            .ThenByDescending(kvp => kvp.Key.Len)
            .Take(maxSymbols)
            .Select(kvp => UnpackKey(kvp.Key.Key, kvp.Key.Len))
            .ToArray();

        return new FsstCodec(picked);
    }

    /// <summary>Compresses <paramref name="input"/> using this FSST symbol table.</summary>
    public byte[] Compress(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return [];
        }

        var output = new List<byte>(input.Length);
        int pos = 0;
        while (pos < input.Length)
        {
            int maxLen = Math.Min(MaxSymbolLength, input.Length - pos);
            bool matched = false;

            // Longest-match lookup
            for (int len = maxLen; len >= 1; len--)
            {
                if (_lookupByLen[len].Count == 0) continue;
                ulong key = PackKey(input.Slice(pos, len));
                if (_lookupByLen[len].TryGetValue(key, out byte code))
                {
                    output.Add(code);
                    pos += len;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                output.Add(EscapeCode);
                output.Add(input[pos]);
                pos++;
            }
        }

        return output.ToArray();
    }

    /// <summary>Decompresses an FSST-encoded payload into <paramref name="destination"/>, returning decoded byte count.</summary>
    public int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        int src = 0;
        int dst = 0;

        while (src < compressed.Length)
        {
            byte code = compressed[src++];
            if (code == EscapeCode)
            {
                if (src >= compressed.Length)
                    throw new InvalidDataException("Truncated FSST escape sequence.");
                if (dst >= destination.Length)
                    throw new InvalidDataException("FSST destination buffer overflow.");
                destination[dst++] = compressed[src++];
            }
            else
            {
                if (code >= _symbols.Length)
                    throw new InvalidDataException($"Invalid FSST symbol code {code} (table size {_symbols.Length}).");
                byte[] sym = _symbols[code];
                if (sym.Length > destination.Length - dst)
                    throw new InvalidDataException("FSST destination buffer overflow.");
                sym.CopyTo(destination.Slice(dst, sym.Length));
                dst += sym.Length;
            }
        }

        return dst;
    }

    /// <summary>
    /// Compares an FSST-compressed value against an uncompressed <paramref name="target"/> in the compressed domain
    /// with zero heap allocation and without decompressing the entire buffer on mismatch.
    /// </summary>
    public bool EqualsCompressed(ReadOnlySpan<byte> compressed, ReadOnlySpan<byte> target)
    {
        int src = 0;
        int pos = 0;

        while (src < compressed.Length)
        {
            byte code = compressed[src++];
            if (code == EscapeCode)
            {
                if (src >= compressed.Length)
                    throw new InvalidDataException("Truncated FSST escape sequence.");
                if (pos >= target.Length || target[pos] != compressed[src++])
                    return false;
                pos++;
            }
            else
            {
                if (code >= _symbols.Length)
                    throw new InvalidDataException($"Invalid FSST symbol code {code} (table size {_symbols.Length}).");
                ReadOnlySpan<byte> sym = _symbols[code];
                if (sym.Length > target.Length - pos || !target.Slice(pos, sym.Length).SequenceEqual(sym))
                    return false;
                pos += sym.Length;
            }
        }

        return pos == target.Length;
    }

    /// <summary>
    /// Checks whether an FSST-compressed value starts with <paramref name="prefix"/> in the compressed domain
    /// with zero heap allocation and early exit on the first mismatching byte.
    /// </summary>
    public bool StartsWithCompressed(ReadOnlySpan<byte> compressed, ReadOnlySpan<byte> prefix)
    {
        if (prefix.IsEmpty)
            return true;

        int src = 0;
        int pos = 0;

        while (src < compressed.Length)
        {
            byte code = compressed[src++];
            if (code == EscapeCode)
            {
                if (src >= compressed.Length)
                    throw new InvalidDataException("Truncated FSST escape sequence.");
                if (compressed[src++] != prefix[pos])
                    return false;
                pos++;
                if (pos == prefix.Length)
                    return true;
            }
            else
            {
                if (code >= _symbols.Length)
                    throw new InvalidDataException($"Invalid FSST symbol code {code} (table size {_symbols.Length}).");
                ReadOnlySpan<byte> sym = _symbols[code];
                int compareLen = Math.Min(sym.Length, prefix.Length - pos);
                if (!sym.Slice(0, compareLen).SequenceEqual(prefix.Slice(pos, compareLen)))
                    return false;
                pos += compareLen;
                if (pos == prefix.Length)
                    return true;
            }
        }

        return false;
    }

    private static ulong PackKey(ReadOnlySpan<byte> bytes)
    {
        ulong key = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            key |= (ulong)bytes[i] << (i * 8);
        }
        return key;
    }

    private static byte[] UnpackKey(ulong key, int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(key >> (i * 8));
        }
        return bytes;
    }
}
