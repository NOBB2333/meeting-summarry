using OpenCap.Core;

namespace OpenCap.Speech;

/// <summary>Development models may be listed read-only but need explicit selection in production.</summary>
public static class ModelSelectionPolicy
{
    public static bool CanSelectAutomatically(string directory)
    {
        if (AppIdentity.IsDevelopment) return true;
        try
        {
            string candidate = CanonicalDirectory(directory);
            StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var developmentRoots = new List<string> { Path.Combine(AppIdentity.DevelopmentDataDirectory, "models") };
            if (OperatingSystem.IsMacOS())
                developmentRoots.Add(Path.Combine(AppIdentity.LocalDataRoot, "org.OpenCap.OpenCap-Dev", "models"));
            return developmentRoots.Select(CanonicalDirectory).All(root => !string.Equals(candidate, root, comparison)
                && !candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A path that cannot be classified must not be selected silently.
            return false;
        }
    }

    private static string CanonicalDirectory(string path)
    {
        string full = Path.GetFullPath(path);
        string current = Path.GetPathRoot(full) ?? throw new IOException("模型目录无效。");
        foreach (string part in full[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var directory = new DirectoryInfo(current);
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                current = directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                    ?? throw new IOException("无法确认模型目录链接。");
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
    }
}
