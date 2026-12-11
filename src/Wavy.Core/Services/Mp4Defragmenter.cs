using System.Buffers.Binary;
using System.Text;

namespace Wavy.Core.Services;

/// <summary>
/// Repackages a fragmented MP4 (the DASH layout YouTube serves: an empty moov followed by
/// moof+mdat pairs) into a plain single-track MP4 with a full sample table. The audio samples are
/// copied unchanged. Windows' Source Reader, which Wavy uses for EQ and normalization, returns no
/// samples at all for the fragmented layout.
/// </summary>
public static class Mp4Defragmenter
{
    public static bool IsFragmented(byte[] file) =>
        FindTop(file, "moov") is { } moov && FindChild(file, moov.Body, moov.End, "mvex") is not null;

    /// <summary>Returns a plain MP4, the input itself when it is not fragmented, or null if it cannot be read.</summary>
    public static byte[]? Defragment(byte[] file)
    {
        try
        {
            if (FindTop(file, "moov") is not { } moov)
                return null;
            if (FindChild(file, moov.Body, moov.End, "mvex") is null)
                return file;

            var trex = FindChild(file, moov.Body, moov.End, "mvex") is { } mvex ? FindChild(file, mvex.Body, mvex.End, "trex") : null;
            uint trexDuration = 0, trexSize = 0;
            if (trex is { } t)
            {
                trexDuration = U32(file, t.Body + 12);
                trexSize = U32(file, t.Body + 16);
            }

            var samples = new List<(long Offset, uint Size, uint Duration)>();
            foreach (var box in Children(file, 0, file.Length))
            {
                if (box.Type != "moof")
                    continue;
                foreach (var traf in Children(file, box.Body, box.End))
                {
                    if (traf.Type != "traf")
                        continue;
                    ReadTraf(file, box.Start, traf, trexDuration, trexSize, samples);
                }
            }

            if (samples.Count == 0)
                return null;

            var mdatSize = samples.Sum(s => (long)s.Size);
            var ftyp = FindTop(file, "ftyp");
            var ftypBytes = ftyp is { } f ? file.AsSpan(f.Start, f.End - f.Start).ToArray() : Array.Empty<byte>();

            // The chunk offset depends on the moov size, which does not depend on the offset value.
            var moovBytes = BuildMoov(file, moov, samples, 0);
            var dataStart = ftypBytes.Length + moovBytes.Length + 8;
            moovBytes = BuildMoov(file, moov, samples, (uint)dataStart);

            var output = new byte[ftypBytes.Length + moovBytes.Length + 8 + mdatSize];
            var w = 0;
            ftypBytes.CopyTo(output, w); w += ftypBytes.Length;
            moovBytes.CopyTo(output, w); w += moovBytes.Length;
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(w), (uint)(8 + mdatSize));
            Encoding.ASCII.GetBytes("mdat").CopyTo(output, w + 4);
            w += 8;
            foreach (var s in samples)
            {
                if (s.Offset < 0 || s.Offset + s.Size > file.Length)
                    return null;
                Buffer.BlockCopy(file, (int)s.Offset, output, w, (int)s.Size);
                w += (int)s.Size;
            }
            return output;
        }
        catch
        {
            return null;
        }
    }

    private static void ReadTraf(byte[] b, int moofStart, Box traf, uint trexDuration, uint trexSize,
        List<(long, uint, uint)> samples)
    {
        long baseOffset = moofStart;
        uint defaultDuration = trexDuration, defaultSize = trexSize;
        if (FindChild(b, traf.Body, traf.End, "tfhd") is { } tfhd)
        {
            var flags = U32(b, tfhd.Body) & 0xFFFFFF;
            var p = tfhd.Body + 8; // version/flags + track id
            if ((flags & 0x01) != 0) { baseOffset = (long)U64(b, p); p += 8; }
            if ((flags & 0x02) != 0) p += 4;
            if ((flags & 0x08) != 0) { defaultDuration = U32(b, p); p += 4; }
            if ((flags & 0x10) != 0) { defaultSize = U32(b, p); p += 4; }
        }

        foreach (var trun in Children(b, traf.Body, traf.End))
        {
            if (trun.Type != "trun")
                continue;
            var flags = U32(b, trun.Body) & 0xFFFFFF;
            var count = U32(b, trun.Body + 4);
            var p = trun.Body + 8;
            long dataOffset = baseOffset;
            if ((flags & 0x001) != 0) { dataOffset = baseOffset + (int)U32(b, p); p += 4; }
            if ((flags & 0x004) != 0) p += 4;
            for (var i = 0; i < count; i++)
            {
                var duration = defaultDuration;
                var size = defaultSize;
                if ((flags & 0x100) != 0) { duration = U32(b, p); p += 4; }
                if ((flags & 0x200) != 0) { size = U32(b, p); p += 4; }
                if ((flags & 0x400) != 0) p += 4;
                if ((flags & 0x800) != 0) p += 4;
                samples.Add((dataOffset, size, duration));
                dataOffset += size;
            }
        }
    }

    private static byte[] BuildMoov(byte[] b, Box moov, List<(long Offset, uint Size, uint Duration)> samples, uint chunkOffset)
    {
        var mediaDuration = samples.Sum(s => (long)s.Duration);
        uint movieTimescale = 1000;
        if (FindChild(b, moov.Body, moov.End, "mvhd") is { } mvhd)
            movieTimescale = b[mvhd.Body] == 1 ? U32(b, mvhd.Body + 20) : U32(b, mvhd.Body + 12);

        uint mediaTimescale = 0;
        if (FindPath(b, moov, "trak", "mdia", "mdhd") is { } mdhd)
            mediaTimescale = b[mdhd.Body] == 1 ? U32(b, mdhd.Body + 20) : U32(b, mdhd.Body + 12);
        var movieDuration = mediaTimescale > 0 ? mediaDuration * movieTimescale / mediaTimescale : mediaDuration;

        byte[] Rebuild(Box box)
        {
            switch (box.Type)
            {
                case "moov": case "trak": case "mdia": case "minf":
                {
                    var parts = Children(b, box.Body, box.End)
                        .Where(c => c.Type != "mvex")
                        .Select(Rebuild)
                        .ToList();
                    return Wrap(box.Type, parts.SelectMany(x => x).ToArray());
                }
                case "stbl":
                {
                    var parts = new List<byte[]>();
                    if (FindChild(b, box.Body, box.End, "stsd") is { } stsd)
                        parts.Add(b.AsSpan(stsd.Start, stsd.End - stsd.Start).ToArray());
                    parts.Add(Stts(samples));
                    parts.Add(FullBox("stsc", w => { w(1); w(1); w((uint)samples.Count); w(1); }));
                    parts.Add(FullBox("stsz", w => { w(0); w((uint)samples.Count); foreach (var s in samples) w(s.Size); }));
                    parts.Add(FullBox("stco", w => { w(1); w(chunkOffset); }));
                    return Wrap("stbl", parts.SelectMany(x => x).ToArray());
                }
                case "mvhd":
                    return WithDuration(box, b[box.Body] == 1 ? 24 : 16, b[box.Body] == 1, movieDuration);
                case "tkhd":
                    return WithDuration(box, b[box.Body] == 1 ? 28 : 20, b[box.Body] == 1, movieDuration);
                case "mdhd":
                    return WithDuration(box, b[box.Body] == 1 ? 24 : 16, b[box.Body] == 1, mediaDuration);
                default:
                    return b.AsSpan(box.Start, box.End - box.Start).ToArray();
            }
        }

        byte[] WithDuration(Box box, int offset, bool wide, long duration)
        {
            var copy = b.AsSpan(box.Start, box.End - box.Start).ToArray();
            var at = box.Body - box.Start + offset;
            if (wide) BinaryPrimitives.WriteUInt64BigEndian(copy.AsSpan(at), (ulong)duration);
            else BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(at), (uint)Math.Min(uint.MaxValue, duration));
            return copy;
        }

        return Rebuild(moov);
    }

    private static byte[] Stts(List<(long Offset, uint Size, uint Duration)> samples)
    {
        var runs = new List<(uint Count, uint Duration)>();
        foreach (var s in samples)
        {
            if (runs.Count > 0 && runs[^1].Duration == s.Duration)
                runs[^1] = (runs[^1].Count + 1, s.Duration);
            else
                runs.Add((1, s.Duration));
        }
        return FullBox("stts", w => { w((uint)runs.Count); foreach (var r in runs) { w(r.Count); w(r.Duration); } });
    }

    private static byte[] FullBox(string type, Action<Action<uint>> body)
    {
        var values = new List<uint> { 0 }; // version 0, flags 0
        body(values.Add);
        var payload = new byte[values.Count * 4];
        for (var i = 0; i < values.Count; i++)
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(i * 4), values[i]);
        return Wrap(type, payload);
    }

    private static byte[] Wrap(string type, byte[] payload)
    {
        var box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    private readonly record struct Box(string Type, int Start, int Body, int End);

    private static IEnumerable<Box> Children(byte[] b, int start, int end)
    {
        var p = start;
        while (p + 8 <= end)
        {
            long size = U32(b, p);
            var header = 8;
            if (size == 1) { size = (long)U64(b, p + 8); header = 16; }
            else if (size == 0) size = end - p;
            if (size < header || p + size > end)
                yield break;
            yield return new Box(Encoding.ASCII.GetString(b, p + 4, 4), p, p + header, (int)(p + size));
            p += (int)size;
        }
    }

    private static Box? FindTop(byte[] b, string type) => FindChild(b, 0, b.Length, type);

    private static Box? FindChild(byte[] b, int start, int end, string type)
    {
        foreach (var box in Children(b, start, end))
            if (box.Type == type)
                return box;
        return null;
    }

    private static Box? FindPath(byte[] b, Box root, params string[] path)
    {
        Box? current = root;
        foreach (var type in path)
        {
            if (current is not { } c || FindChild(b, c.Body, c.End, type) is not { } next)
                return null;
            current = next;
        }
        return current;
    }

    private static uint U32(byte[] b, int p) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p));
    private static ulong U64(byte[] b, int p) => BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(p));
}
