using System.Text;

namespace LLMTray.Core.Models;

/// <summary>
/// A GGUF file's chat templates, and whether it carries data no part of the model owns (adr/0030).
/// Only the header and the bytes outside the weights are read; nothing is executed.
/// </summary>
/// <param name="Templates">Every chat template by its key: llama.cpp takes <c>tokenizer.chat_template.tool_use</c> when tools are sent.</param>
/// <param name="HiddenBytes">Bytes after the weights, or in a large gap before or between them, when they aren't all zero; 0 otherwise.</param>
/// <param name="TooLong">The header is far longer than any real model's: it wasn't read to its end.</param>
public sealed record GgufLayout(IReadOnlyDictionary<string, string> Templates, long HiddenBytes, bool TooLong = false)
{
    /// <summary>Strings and entries in a header: the largest vocabularies have a few hundred thousand. Past this, reading would only keep the app busy.</summary>
    const ulong MaxItems = 20_000_000;
    const ulong MaxString = 64 << 20;

    sealed class TooLongException : Exception;

    const string TemplateKey = "tokenizer.chat_template";

    /// <summary>Gaps between tensors are added up from this size on: hundreds of them hold as much as one large one.</summary>
    const long CountedGap = 512;

    /// <summary>A gap this small is ordinary alignment; a program doesn't fit in it.</summary>
    const long SmallGap = 4096;

    /// <summary>
    /// Elements per block and bytes per block of each tensor type (ggml's type_traits, as of the pinned
    /// llama.cpp b13669). A type not here leaves the file's end unknown: it isn't judged.
    /// </summary>
    static readonly Dictionary<uint, (ulong Elements, ulong Bytes)> Types = new()
    {
        [0] = (1, 4), [1] = (1, 2), [2] = (32, 18), [3] = (32, 20), [6] = (32, 22), [7] = (32, 24), [8] = (32, 34), [9] = (32, 36),
        [10] = (256, 84), [11] = (256, 110), [12] = (256, 144), [13] = (256, 176), [14] = (256, 210), [15] = (256, 292),
        [16] = (256, 66), [17] = (256, 74), [18] = (256, 98), [19] = (256, 50), [20] = (32, 18), [21] = (256, 110), [22] = (256, 82), [23] = (256, 136),
        [24] = (1, 1), [25] = (1, 2), [26] = (1, 4), [27] = (1, 8), [28] = (1, 8), [29] = (256, 56), [30] = (1, 2),
        [34] = (256, 54), [35] = (256, 66), [39] = (32, 17), [40] = (64, 36), [41] = (128, 18), [42] = (64, 18), [43] = (1, 1),
        [143] = (128, 28),
    };

    /// <summary>Null when the file can't be read as a GGUF: llama-server says what's wrong with it.</summary>
    public static GgufLayout? TryRead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return Read(stream);
        }
        catch (TooLongException)
        {
            return new(new Dictionary<string, string>(), 0, TooLong: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    public static GgufLayout Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != 0x46554747) throw new InvalidDataException("not a GGUF file");
        if (reader.ReadUInt32() < 2) throw new InvalidDataException("GGUF version 1");
        var tensors = reader.ReadUInt64();
        var count = reader.ReadUInt64();
        if (tensors > MaxItems || count > MaxItems) throw new TooLongException();
        var templates = new Dictionary<string, string>(StringComparer.Ordinal);
        ulong alignment = 32;
        for (ulong i = 0; i < count; i++)
        {
            var key = Text(reader);
            var type = reader.ReadUInt32();
            if (type == 8 && key.StartsWith(TemplateKey, StringComparison.Ordinal)) templates[key] = Text(reader);
            else if (type == 4 && key == "general.alignment") alignment = reader.ReadUInt32();
            else Skip(reader, type);
        }
        if (alignment == 0 || (alignment & (alignment - 1)) != 0) throw new InvalidDataException("bad alignment");

        var ends = new List<(ulong From, ulong To)>();
        var known = true;
        for (ulong i = 0; i < tensors; i++)
        {
            Text(reader);
            var dimensions = reader.ReadUInt32();
            if (dimensions > 8) throw new InvalidDataException("bad tensor");
            ulong elements = 1;
            for (var d = 0; d < dimensions; d++) elements = checked(elements * reader.ReadUInt64());
            var type = reader.ReadUInt32();
            var offset = reader.ReadUInt64();
            if (Types.TryGetValue(type, out var block)) ends.Add((offset, checked(offset + elements / block.Elements * block.Bytes)));
            else known = false;
        }
        if (!known) return new(templates, 0);

        // No tensors (the first file of some split models): all that follows the header is padding.
        var header = stream.Position;
        var data = checked((long)(((ulong)header + alignment - 1) / alignment * alignment));
        long hidden = 0;
        if (data - header > SmallGap && !Zeros(stream, header, Math.Min(data, stream.Length))) hidden += data - header;
        // Between tensors there's only alignment, but the file says how much that is.
        ulong end = 0;
        long between = 0;
        foreach (var (from, to) in ends.OrderBy(e => e.From))
        {
            var (gapStart, gapEnd) = (checked(data + (long)end), checked(data + (long)from));
            if (gapEnd - gapStart >= CountedGap && gapStart < stream.Length && !Zeros(stream, gapStart, Math.Min(gapEnd, stream.Length))) between += gapEnd - gapStart;
            end = Math.Max(end, to);
        }
        if (between > SmallGap) hidden += between;
        // The last tensor's own padding is part of the tail here: it's zeros in an honest file.
        var tail = checked(data + (long)end);
        if (stream.Length > tail && !Zeros(stream, tail, stream.Length)) hidden += stream.Length - tail;
        return new(templates, hidden);
    }

    static bool Zeros(Stream stream, long from, long to)
    {
        stream.Seek(from, SeekOrigin.Begin);
        var buffer = new byte[1 << 16];
        for (var left = to - from; left > 0;)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
            if (read == 0) return true;
            if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0)) return false;
            left -= read;
        }
        return true;
    }

    static string Text(BinaryReader reader)
    {
        var length = Within(reader, reader.ReadUInt64());
        if ((ulong)length > MaxString) throw new TooLongException();
        var bytes = reader.ReadBytes((int)length);
        return Encoding.UTF8.GetString(bytes);
    }

    static long Within(BinaryReader reader, ulong length)
    {
        var left = reader.BaseStream.Length - reader.BaseStream.Position;
        return length <= (ulong)left ? (long)length : throw new InvalidDataException("longer than the file");
    }

    static void Skip(BinaryReader reader, uint type)
    {
        if (type == 8)
        {
            reader.BaseStream.Seek(Within(reader, reader.ReadUInt64()), SeekOrigin.Current);
        }
        else if (type == 9)
        {
            var of = reader.ReadUInt32();
            var count = reader.ReadUInt64();
            if (Width(of) is ulong width) reader.BaseStream.Seek(Within(reader, checked(count * width)), SeekOrigin.Current);
            // Arrays of arrays: llama.cpp doesn't load them.
            else if (of != 8) throw new InvalidDataException("unknown value type");
            else if (count > MaxItems) throw new TooLongException();
            else for (ulong i = 0; i < count; i++) Skip(reader, of);
        }
        else
        {
            reader.BaseStream.Seek(Within(reader, Width(type) ?? throw new InvalidDataException("unknown value type")), SeekOrigin.Current);
        }
    }

    static ulong? Width(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => null,
    };
}
