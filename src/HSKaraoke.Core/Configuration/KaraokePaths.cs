namespace HSKaraoke.Core.Configuration;

/// <summary>Bound from the "HSKaraoke" configuration section (or HSKARAOKE__* environment variables).</summary>
public sealed class KaraokeOptions
{
    public const string Section = "HSKaraoke";

    /// <summary>Root for database, media, spectra, logs and backups. Null → OS default.</summary>
    public string? DataDir { get; set; }

    /// <summary>Optional separate media location (e.g. a large second drive). Null → {DataDir}/media.</summary>
    public string? MediaDir { get; set; }
}

/// <summary>Resolved on-disk layout of an installation.</summary>
public sealed record KaraokePaths(string DataDir, string Database, string Media, string Spectra, string Logs, string Backups)
{
    /// <summary>OS default data root: %ProgramData%\HSKaraoke, /var/lib/hskaraoke, or ~/Library/Application Support/HSKaraoke.</summary>
    public static string DefaultDataDir() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HSKaraoke")
            : OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "HSKaraoke")
                : "/var/lib/hskaraoke";

    /// <param name="options">Configured values.</param>
    /// <param name="baseDir">Directory that relative paths are resolved against (the content root).</param>
    public static KaraokePaths From(KaraokeOptions options, string baseDir)
    {
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(options.DataDir) ? DefaultDataDir() : options.DataDir, baseDir);
        var media = string.IsNullOrWhiteSpace(options.MediaDir)
            ? Path.Combine(root, "media")
            : Path.GetFullPath(options.MediaDir, baseDir);
        return new KaraokePaths(
            root,
            Path.Combine(root, "db", "karaoke.db"),
            media,
            Path.Combine(root, "spectra"),
            Path.Combine(root, "logs"),
            Path.Combine(root, "backups"));
    }

    public void EnsureCreated()
    {
        foreach (var d in new[] { DataDir, Path.GetDirectoryName(Database)!, Media, Spectra, Logs, Backups })
            Directory.CreateDirectory(d);
    }
}
