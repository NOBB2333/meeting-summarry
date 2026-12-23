using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>Downscales packed BGRA frames to at most 640×360 opaque BGRA for UI previews.</summary>
public sealed class ScreenPreviewScaler
{
    public const int MaximumBytes = 640 * 360 * 4;
    private readonly int _sourceWidth, _sourceHeight;
    private readonly int[] _columns;

    public ScreenPreviewScaler(int sourceWidth, int sourceHeight)
    {
        if (sourceWidth < 1 || sourceHeight < 1) throw new ArgumentOutOfRangeException(nameof(sourceWidth));
        (_sourceWidth, _sourceHeight) = (sourceWidth, sourceHeight);
        double scale = Math.Min(1, Math.Min(640d / sourceWidth, 360d / sourceHeight));
        Width = Math.Max(1, (int)Math.Round(sourceWidth * scale, MidpointRounding.AwayFromZero));
        Height = Math.Max(1, (int)Math.Round(sourceHeight * scale, MidpointRounding.AwayFromZero));
        Stride = checked(Width * 4);
        _columns = new int[Width];
        for (int x = 0; x < Width; x++) _columns[x] = checked((int)((long)x * sourceWidth / Width) * 4);
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int ByteLength => checked(Stride * Height);

    public ScreenPreviewInfo Scale(ReadOnlySpan<byte> pixels, int stride, byte[] destination, long timestampMicroseconds)
    {
        if (stride < checked(_sourceWidth * 4) || (long)stride * _sourceHeight > pixels.Length)
            throw new ArgumentException("预览画面的步长或缓冲区长度无效。", nameof(pixels));
        if (destination.Length < ByteLength)
            throw new ArgumentException("预览目标缓冲区太小。", nameof(destination));
        for (int y = 0; y < Height; y++)
        {
            int inputRow = checked((int)((long)y * _sourceHeight / Height) * stride);
            int outputRow = y * Stride;
            for (int x = 0; x < Width; x++)
            {
                int source = inputRow + _columns[x], target = outputRow + x * 4;
                destination[target] = pixels[source];
                destination[target + 1] = pixels[source + 1];
                destination[target + 2] = pixels[source + 2];
                destination[target + 3] = 255;
            }
        }
        return new ScreenPreviewInfo(Width, Height, Stride, timestampMicroseconds);
    }
}
