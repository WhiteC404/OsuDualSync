using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsuDualSync;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LazerToStableBeatmapMode
{
    Hardlink,
    Osz
}

public sealed class SyncConfig
{
    public string StableDir { get; set; } = @"E:\osu!";
    public string StableExe { get; set; } = @"E:\osu!\osu!.exe";
    public string LazerDataDir { get; set; } = @"E:\osu!lazer\osu-lazer";
    public string LazerExe { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "osulazer", "current", "osu!.exe");
    public string BackupDir { get; set; } = @"E:\osu!lazer\OsuDualSync_Backups";
    public string StagingDir { get; set; } = @"E:\osu!lazer\OsuDualSync_Staging";
    public string StateFile { get; set; } = @"E:\osu!lazer\OsuDualSync_state.json";

    public bool SyncBeatmapsLazerToStable { get; set; } = true;
    public LazerToStableBeatmapMode LazerToStableMode { get; set; } = LazerToStableBeatmapMode.Hardlink;
    public bool SyncBeatmapsStableToLazer { get; set; } = true;
    public bool SyncScoresStableToLazer { get; set; } = true;
    public bool OnlySyncScoresInScoresDb { get; set; } = true;
    public bool SyncCollectionsLazerToStable { get; set; } = true;
    public bool SyncCollectionsStableToLazer { get; set; } = true;

    public int MaxBackupsToKeep { get; set; } = 5;
    public int MaxLazerCliBatchFiles { get; set; } = 40;
    public int LazerIpcWaitSeconds { get; set; } = 8;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static SyncConfig LoadOrCreate(string configPath)
    {
        if (File.Exists(configPath))
        {
            var json = File.ReadAllText(configPath);
            var cfg = JsonSerializer.Deserialize<SyncConfig>(json, JsonOpts) ?? new SyncConfig();
            cfg.RefreshDetectedPaths();
            return cfg;
        }

        var fresh = new SyncConfig();
        fresh.RefreshDetectedPaths();
        fresh.Save(configPath);
        return fresh;
    }

    public void Save(string configPath)
    {
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = configPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
        File.Move(tmp, configPath, overwrite: true);
    }

    public void RefreshDetectedPaths()
    {
        // Auto-read %APPDATA%\osu\storage.ini if present so moving lazer again won't break config
        var storageIni = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "osu", "storage.ini");
        if (File.Exists(storageIni))
        {
            foreach (var rawLine in File.ReadAllLines(storageIni))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("FullPath", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = line.IndexOf('=');
                    if (idx > 0)
                    {
                        var detected = line[(idx + 1)..].Trim();
                        if (Directory.Exists(detected))
                        {
                            LazerDataDir = detected;
                        }
                    }
                }
            }
        }

        if (!File.Exists(LazerExe))
        {
            var fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "osulazer", "osu!.exe");
            if (File.Exists(fallback))
                LazerExe = fallback;
        }
    }
}

public sealed class SyncState
{
    public Dictionary<string, string> LazerSetToStableFolder { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SentReplaySha256 { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? LastSyncUtc { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static SyncState Load(string path)
    {
        if (!File.Exists(path)) return new SyncState();
        try
        {
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<SyncState>(json, JsonOpts) ?? new SyncState();
            loaded.LazerSetToStableFolder = new Dictionary<string, string>(
                loaded.LazerSetToStableFolder ?? new(), StringComparer.OrdinalIgnoreCase);
            loaded.SentReplaySha256 = new HashSet<string>(
                loaded.SentReplaySha256 ?? new(), StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch
        {
            return new SyncState();
        }
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        LastSyncUtc = DateTimeOffset.UtcNow;
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }
}
