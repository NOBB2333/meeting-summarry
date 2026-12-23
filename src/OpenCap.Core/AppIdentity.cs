namespace OpenCap.Core;

/// <summary>Compile-time identities keep developer data and credentials separate from production.</summary>
public static class AppIdentity
{
#if OPENCAP_PRODUCTION
    public static bool IsDevelopment => false;
    public const string Flavor = "Production";
    public const string DisplayName = "OpenCap";
    public const string DataDirectoryName = "OpenCap4";
    public const string CredentialPrefix = "OpenCap4 AI ";
#else
    public static bool IsDevelopment => true;
    public const string Flavor = "Development";
    public const string DisplayName = "OpenCap";
    public const string DataDirectoryName = "OpenCap4-Development";
    public const string CredentialPrefix = "OpenCap4-Development AI ";
#endif
    public const string DevelopmentDataDirectoryName = "OpenCap4-Development";
    public const string DevelopmentCredentialPrefix = "OpenCap4-Development AI ";
    public static string LocalDataRoot
    {
        get
        {
            string data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(data)) return data;
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile)) throw new IOException("无法确定应用数据目录。");
            return Path.Combine(profile, ".local", "share");
        }
    }
    public static string DataDirectory => Path.Combine(LocalDataRoot, DataDirectoryName);
    public static string DevelopmentDataDirectory => Path.Combine(LocalDataRoot, DevelopmentDataDirectoryName);

    // Locks must be shared by both flavors when they operate on the same recording fragment.
    // Keeping the existing location also coordinates with 4.0 development builds already running.
    public static string RecordingCoordinationDirectory => DevelopmentDataDirectory;
}
