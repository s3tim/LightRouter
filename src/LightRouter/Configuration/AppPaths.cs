namespace LightRouter.Configuration;

/// <summary>All files the router writes. Default root: %LOCALAPPDATA%\LightRouter.</summary>
public sealed class AppPaths
{
    public string DataDir { get; }
    public string ConfigPath => Path.Combine(DataDir, "config.json");
    public string BackupPath => Path.Combine(DataDir, "config.backup.json");
    public string SecretsPath => Path.Combine(DataDir, "secrets.bin");
    public string StatsPath => Path.Combine(DataDir, "stats.json");
    public string CatalogCachePath => Path.Combine(DataDir, "models.cache.json");
    public string LogPath => Path.Combine(DataDir, "lightrouter.log");
    public string LogPathOld => Path.Combine(DataDir, "lightrouter.1.log");

    private AppPaths(string dataDir) => DataDir = dataDir;

    public static AppPaths Resolve(string? overridePath = null)
    {
        var dir = overridePath;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Environment.GetEnvironmentVariable("LIGHTROUTER_DATA");
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LightRouter");

        dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir.Trim()));
        Directory.CreateDirectory(dir);
        return new AppPaths(dir);
    }
}
