using AwA.Arc;

namespace OpenCap.App.Shell;

/// <summary>Caps AwA.Arc spring motion level globally while preserving theme and accessibility preferences.</summary>
internal static class MotionPreferenceController
{
    internal static void Apply(bool reduced)
    {
        try
        {
            ArcTheme.Apply(t => t.Motion(reduced ? ArcMotionLevel.Reduced : ArcMotionLevel.Full));
        }
        catch (InvalidOperationException)
        {
            // Headless tests safely skip when ArcTheme is not registered.
        }
    }
}
