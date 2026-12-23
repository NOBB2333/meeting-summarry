using System.Buffers.Binary;

namespace OpenCap.Speech;

/// <summary>Reads bounded mono PCM16 RIFF samples for the interop probe.</summary>
internal static class PcmWaveReader
{
    public static float[] Read16KhzMono(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 12 || !data.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !data.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("音频不是 RIFF/WAVE 文件。");
        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (riffSize < 4 || (long)riffSize + 8 > data.Length)
            throw new InvalidDataException("WAV 文件不完整。");
        int end = checked((int)riffSize + 8);
        bool validFormat = false;
        int sampleOffset = -1, sampleBytes = 0;
        for (int offset = 12; offset + 8 <= end;)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4, 4));
            long chunkEnd = (long)offset + 8 + size;
            if (chunkEnd > end || chunkEnd + (size & 1) > end)
                throw new InvalidDataException("WAV 数据块不完整。");
            if (data.AsSpan(offset, 4).SequenceEqual("fmt "u8))
            {
                if (size < 16) throw new InvalidDataException("WAV 格式块无效。");
                var format = data.AsSpan(offset + 8, 16);
                validFormat = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) == 1
                    && BinaryPrimitives.ReadUInt32LittleEndian(format[4..]) == 16000
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[12..]) == 2
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
            }
            else if (data.AsSpan(offset, 4).SequenceEqual("data"u8) && sampleOffset < 0)
            {
                sampleOffset = offset + 8;
                sampleBytes = checked((int)size);
            }
            offset = checked((int)(chunkEnd + (size & 1)));
        }
        if (!validFormat || sampleOffset < 0 || sampleBytes == 0 || (sampleBytes & 1) != 0)
            throw new InvalidDataException("互操作测试需要非空的 16 kHz 单声道 PCM16 WAV。 ");
        var samples = new float[sampleBytes / 2];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(sampleOffset + i * 2, 2)) / 32768f;
        return samples;
    }
}
