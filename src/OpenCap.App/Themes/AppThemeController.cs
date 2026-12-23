using AwA.Arc;
using AwA.Arc.Themes.Corners;

namespace OpenCap.App.Shell;

/// <summary>Bridges OpenCap theme preferences to AwA.Arc's OKLCH reactive theme engine.</summary>
public static class AppThemeController
{
    public const string AccentHex = "#2554D9";
    public static event Action? ThemeChanged;

    public static void ConfigureStartup(ArcThemeBuilder theme, string? preference = null)
        => theme
            .Appearance(ParseAppearance(preference))
            .Accent(AccentHex)
            .HalfCorners()
            .Motion(ArcMotionLevel.Full);

    public static void Apply(string? preference)
    {
        try
        {
            ArcAppearance appearance = ParseAppearance(preference);
            ArcTheme.Apply(t => t.Appearance(appearance).Accent(AccentHex).HalfCorners());
            ThemeChanged?.Invoke();
        }
        catch (InvalidOperationException)
        {
            // Headless unit tests without ArcTheme.Register() safely ignore theme updates.
        }
    }

    public static void ToggleCurrent() => Apply(IsCurrentlyDark() ? "light" : "dark");

    public static bool IsCurrentlyDark()
    {
        try
        {
            return ArcTheme.Current.Appearance == ArcAppearance.Dark;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static ArcAppearance ParseAppearance(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        "dark" => ArcAppearance.Dark,
        _ => ArcAppearance.Light
    };
}
