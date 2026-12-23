using System.Reflection;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.UI;

namespace OpenCap.App.Shell;

public static class AppIconHelper
{
    private const string IdlePngResource = "OpenCap.App.Assets.opencap.png";
    private const string RecordingPngResource = "OpenCap.App.Assets.opencap-recording.png";

    private static readonly Lazy<Bitmap?> s_idleBitmap = new(() => LoadEmbeddedBitmap(IdlePngResource, "Assets/opencap.png"));
    private static readonly Lazy<Bitmap?> s_recordingBitmap = new(() => LoadEmbeddedBitmap(RecordingPngResource, "Assets/opencap-recording.png"));
    private static readonly Lazy<ImageSource?> s_idleSource = new(() => s_idleBitmap.Value is { } bmp ? ImageSource.FromBitmap(bmp) : null);
    private static readonly Lazy<ImageSource?> s_recordingSource = new(() => s_recordingBitmap.Value is { } bmp ? ImageSource.FromBitmap(bmp) : null);

    public static Bitmap? IdleBitmap => s_idleBitmap.Value;
    public static Bitmap? RecordingBitmap => s_recordingBitmap.Value;
    public static ImageSource? IdleImageSource => s_idleSource.Value;
    public static ImageSource? RecordingImageSource => s_recordingSource.Value;

    public static void AttachWindowIcon(bool recording = false)
    {
        // Window icon is set via WindowOptions.Icon during initialization.
        _ = recording;
    }

    private static Bitmap? LoadEmbeddedBitmap(string resourceName, string fallbackRelativePath)
    {
        try
        {
            Assembly asm = typeof(AppIconHelper).Assembly;
            using Stream? stream = asm.GetManifestResourceStream(resourceName);
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return PngCodec.Decode(ms.ToArray());
            }
            string diskPath = Path.Combine(AppContext.BaseDirectory, fallbackRelativePath);
            if (File.Exists(diskPath))
                return PngCodec.Decode(File.ReadAllBytes(diskPath));
            return null;
        }
        catch
        {
            return null;
        }
    }
}
