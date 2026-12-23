using System.Buffers.Binary;

namespace OpenCap.Media;

/// <summary>
/// Keeps the AAC encoder delay out of a delayed track's presentation timeline. The MP4
/// muxer retains negative packets, but otherwise treats their encoder delay as audible
/// once an offset makes their timestamps positive. Only our freshly generated, trailing
/// movie box is edited; media packets and chunk offsets are never moved.
/// </summary>
internal static class Mp4AudioPrimingEditor
{
    private const int MaximumMovieBox = 128 * 1024 * 1024;
    private const uint Moov = 0x6d6f6f76, Mvhd = 0x6d766864, Trak = 0x7472616b,
        Mdia = 0x6d646961, Mdhd = 0x6d646864, Hdlr = 0x68646c72,
        Edts = 0x65647473, Elst = 0x656c7374, Soun = 0x736f756e;

    private readonly record struct Box(int Start, int Length, int Header, uint Type)
    {
        public int Payload => Start + Header;
        public int End => Start + Length;
    }

    public static void Apply(Stream output, long offsetTicks, int offsetNumerator, int offsetDenominator,
        uint skipSamples, int sampleRate)
    {
        if (offsetTicks == 0) return;
        if (offsetTicks < 0 || offsetNumerator <= 0 || offsetDenominator <= 0 || sampleRate <= 0)
            throw new InvalidDataException("音轨偏移或采样率无效。");
        long movieOffset = LocateMovieBox(output, out int movieSize);
        byte[] old = new byte[movieSize];
        output.Position = movieOffset;
        output.ReadExactly(old);
        Box moov = ReadBox(old, 0, old.Length);
        Box mvhd = FindRequired(old, moov, Mvhd);
        uint movieScale = ReadTimescale(old, mvhd);
        Box audioTrack = default, audioMedia = default;
        foreach (Box track in Children(old, moov))
        {
            if (track.Type != Trak) continue;
            Box media = FindRequired(old, track, Mdia);
            Box handler = FindRequired(old, media, Hdlr);
            if (handler.End - handler.Payload < 12) throw InvalidMovie();
            if (ReadU32(old, handler.Payload + 8) != Soun) continue;
            if (audioTrack.Length != 0) throw InvalidMovie();
            audioTrack = track;
            audioMedia = media;
        }
        if (audioTrack.Length == 0) throw InvalidMovie();
        uint mediaScale = ReadTimescale(old, FindRequired(old, audioMedia, Mdhd));
        Box edts = FindRequired(old, audioTrack, Edts);
        Box elst = FindRequired(old, edts, Elst);
        int payload = elst.Payload;
        if (elst.End - payload < 8) throw InvalidMovie();
        int version = old[payload];
        if (version is not (0 or 1)) throw InvalidMovie();
        uint count = ReadU32(old, payload + 4);
        int entrySize = version == 0 ? 12 : 20;
        if (count is not (1 or 2) || elst.End - (payload + 8) != count * entrySize) throw InvalidMovie();
        long oldEmpty = 0, total = 0, oldMedia = 0;
        for (int index = 0; index < count; index++)
        {
            int at = payload + 8 + index * entrySize;
            long duration = version == 0 ? ReadU32(old, at) : checked((long)ReadU64(old, at));
            long media = version == 0 ? ReadI32(old, at + 4) : ReadI64(old, at + 8);
            int rateOffset = at + (version == 0 ? 8 : 16);
            if (ReadU32(old, rateOffset) != 0x00010000) throw InvalidMovie();
            if (count == 2 && index == 0)
            {
                if (media != -1) throw InvalidMovie();
                oldEmpty = duration;
            }
            else
            {
                if (media < 0) throw InvalidMovie();
                oldMedia = media;
            }
            total = checked(total + duration);
        }
        long newEmpty = Scale(offsetTicks, offsetNumerator, movieScale, offsetDenominator);
        long newMedia = Scale(skipSamples, 1, mediaScale, sampleRate);
        long skipMovie = Scale(skipSamples, 1, movieScale, sampleRate);
        long offsetMedia = Scale(offsetTicks, offsetNumerator, mediaScale, offsetDenominator);
        // Refuse to publish if the muxer's edit list is not the known encoder-delay
        // layout. This protects unusual inputs and future FFmpeg behavior changes.
        if (newEmpty <= 0 || newEmpty >= total || newMedia <= 0
            || Math.Abs(oldEmpty - Math.Max(0, newEmpty - skipMovie)) > Math.Max(2, movieScale / 1000)
            || Math.Abs(oldMedia - Math.Max(0, newMedia - offsetMedia)) > Math.Max(2, mediaScale / 1000))
            throw new InvalidDataException("无法确认 AAC 音轨的时间表，合成文件未发布。");

        int replacementLength = checked(elst.Header + 8 + 2 * entrySize);
        int delta = replacementLength - elst.Length;
        byte[] updated = new byte[checked(old.Length + delta)];
        old.AsSpan(0, elst.Start).CopyTo(updated);
        old.AsSpan(elst.End).CopyTo(updated.AsSpan(elst.Start + replacementLength));
        old.AsSpan(elst.Start, elst.Header + 4).CopyTo(updated.AsSpan(elst.Start));
        WriteBoxSize(updated, new Box(elst.Start, replacementLength, elst.Header, Elst), replacementLength);
        WriteU32(updated, payload + 4, 2);
        WriteEntry(updated, payload + 8, version, newEmpty, -1);
        WriteEntry(updated, payload + 8 + entrySize, version, total - newEmpty, newMedia);
        WriteBoxSize(updated, edts, checked(edts.Length + delta));
        WriteBoxSize(updated, audioTrack, checked(audioTrack.Length + delta));
        WriteBoxSize(updated, moov, checked(moov.Length + delta));
        output.Position = movieOffset;
        output.Write(updated);
        output.SetLength(checked(movieOffset + updated.Length));
        output.Position = output.Length;
    }

    private static long LocateMovieBox(Stream stream, out int length)
    {
        long position = 0;
        Span<byte> header = stackalloc byte[16];
        while (position < stream.Length)
        {
            if (stream.Length - position < 8) throw InvalidMovie();
            stream.Position = position;
            stream.ReadExactly(header[..8]);
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            int headerSize = 8;
            if (size == 1)
            {
                stream.ReadExactly(header[8..16]);
                size = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                headerSize = 16;
            }
            else if (size == 0) size = checked((ulong)(stream.Length - position));
            if (size < (ulong)headerSize || size > (ulong)(stream.Length - position)) throw InvalidMovie();
            if (type == Moov)
            {
                if (size > MaximumMovieBox || position + (long)size != stream.Length) throw InvalidMovie();
                length = checked((int)size);
                return position;
            }
            position = checked(position + (long)size);
        }
        throw InvalidMovie();
    }

    private static Box ReadBox(byte[] bytes, int start, int end)
    {
        if (start < 0 || end - start < 8) throw InvalidMovie();
        ulong length = ReadU32(bytes, start);
        int header = 8;
        if (length == 1)
        {
            if (end - start < 16) throw InvalidMovie();
            length = ReadU64(bytes, start + 8);
            header = 16;
        }
        else if (length == 0) length = checked((ulong)(end - start));
        if (length < (ulong)header || length > (ulong)(end - start)) throw InvalidMovie();
        return new Box(start, checked((int)length), header, ReadU32(bytes, start + 4));
    }

    private static List<Box> Children(byte[] bytes, Box parent)
    {
        var children = new List<Box>();
        for (int cursor = parent.Payload; cursor < parent.End;)
        {
            Box child = ReadBox(bytes, cursor, parent.End);
            children.Add(child);
            cursor = child.End;
        }
        return children;
    }

    private static Box FindRequired(byte[] bytes, Box parent, uint type)
    {
        Box found = default;
        foreach (Box child in Children(bytes, parent))
        {
            if (child.Type != type) continue;
            if (found.Length != 0) throw InvalidMovie();
            found = child;
        }
        return found.Length == 0 ? throw InvalidMovie() : found;
    }

    private static uint ReadTimescale(byte[] bytes, Box box)
    {
        if (box.End - box.Payload < 4) throw InvalidMovie();
        int offset = bytes[box.Payload] switch { 0 => 12, 1 => 20, _ => throw InvalidMovie() };
        if (box.End - box.Payload < offset + 4) throw InvalidMovie();
        uint scale = ReadU32(bytes, box.Payload + offset);
        return scale == 0 ? throw InvalidMovie() : scale;
    }

    private static long Scale(long value, long numerator, long multiplier, long denominator)
        => checked((long)(((Int128)value * numerator * multiplier + denominator / 2) / denominator));

    private static void WriteEntry(byte[] bytes, int at, int version, long duration, long media)
    {
        if (version == 0)
        {
            WriteU32(bytes, at, checked((uint)duration));
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at + 4, 4), checked((int)media));
            WriteU32(bytes, at + 8, 0x00010000);
        }
        else
        {
            BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(at, 8), checked((ulong)duration));
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(at + 8, 8), media);
            WriteU32(bytes, at + 16, 0x00010000);
        }
    }

    private static void WriteBoxSize(byte[] bytes, Box box, int length)
    {
        if (box.Header == 16) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(box.Start + 8, 8), checked((ulong)length));
        else WriteU32(bytes, box.Start, checked((uint)length));
    }
    private static uint ReadU32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at, 4));
    private static ulong ReadU64(byte[] bytes, int at) => BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(at, 8));
    private static int ReadI32(byte[] bytes, int at) => BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at, 4));
    private static long ReadI64(byte[] bytes, int at) => BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(at, 8));
    private static void WriteU32(byte[] bytes, int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at, 4), value);
    private static InvalidDataException InvalidMovie() => new("合成文件的 MP4 音轨结构无法安全校正，文件未发布。");
}
