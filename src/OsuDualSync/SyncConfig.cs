using System.Runtime.InteropServices;
using System.Text;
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
    public string StableDir { get; set; } = string.Empty;
    public string StableExe { get; set; } = string.Empty;
    public string LazerDataDir { get; set; } = string.Empty;
    public string LazerExe { get; set; } = string.Empty;
    public string BackupDir { get; set; } = string.Empty;
    public string StagingDir { get; set; } = string.Empty;
    public string StateFile { get; set; } = string.Empty;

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
    public int MaxReplaySendAttempts { get; set; } = 2;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static SyncConfig LoadOrCreate(string configPath, Action<string>? onWarning = null)
        => LoadOrCreate(configPath, onWarning, readOnly: false);

    public static SyncConfig LoadOrCreate(string configPath, Action<string>? onWarning, bool readOnly)
    {
        if (File.Exists(configPath))
        {
            try
            {
                var json = File.ReadAllText(configPath);
                var cfg = JsonSerializer.Deserialize<SyncConfig>(json, JsonOpts) ?? new SyncConfig();
                cfg.RefreshDetectedPaths();
                return cfg;
            }
            catch (Exception ex)
            {
                if (readOnly) throw;
                string corruptPath = configPath + ".corrupt";
                try { File.Copy(configPath, corruptPath, overwrite: true); } catch { }
                (onWarning ?? Console.Error.WriteLine)(
                    $"[警告] 設定檔 {configPath} 損毀（{ex.Message}），已保留損毀副本於 {corruptPath} 並使用預設設定。");
                var fallback = new SyncConfig();
                fallback.RefreshDetectedPaths();
                return fallback;
            }
        }

        var fresh = new SyncConfig();
        fresh.RefreshDetectedPaths();
        if (!readOnly) fresh.Save(configPath);
        return fresh;
    }

    public void Save(string configPath)
    {
        NormalizeValues();
        WriteTextAtomically(configPath, JsonSerializer.Serialize(this, JsonOpts));
    }

    internal static void WriteTextAtomically(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                sw.Write(content);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp))
                try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    public void RefreshDetectedPaths()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            OperatingSystem.IsLinux() ? Environment.SpecialFolderOption.DoNotVerify : Environment.SpecialFolderOption.None);
        string appData = OperatingSystem.IsLinux()
            ? localAppData
            : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        // 1. Detect osu!stable directory & executable (only override if missing or invalid)
        if (string.IsNullOrWhiteSpace(StableDir) || !IsValidStableDir(StableDir))
        {
            string? detectedStable = DetectStableDirectory(localAppData);
            if (!string.IsNullOrEmpty(detectedStable))
                StableDir = detectedStable;
            else if (string.IsNullOrWhiteSpace(StableDir))
                StableDir = Path.Combine(localAppData, "osu!");
        }

        if (string.IsNullOrWhiteSpace(StableExe) || !File.Exists(StableExe))
        {
            StableExe = OperatingSystem.IsLinux()
                ? FindLinuxLauncher("osu-wine")
                : Path.Combine(StableDir, "osu!.exe");
        }

        // 2. Only consult storage.ini when the configured client.realm is missing.
        string defaultLazerDataDir = Path.Combine(appData, "osu");
        bool hasValidConfiguredLazerDir =
            !string.IsNullOrWhiteSpace(LazerDataDir)
            && File.Exists(Path.Combine(LazerDataDir, "client.realm"));

        if (!hasValidConfiguredLazerDir)
        {
            string storageIni = Path.Combine(defaultLazerDataDir, "storage.ini");
            bool detectedFromStorageIni = false;
            if (File.Exists(storageIni))
            {
                try
                {
                    foreach (var rawLine in File.ReadAllLines(storageIni))
                    {
                        var line = rawLine.Trim();
                        var idx = line.IndexOf('=');
                        if (idx <= 0) continue;

                        var key = line[..idx].Trim();
                        if (!key.Equals("FullPath", StringComparison.OrdinalIgnoreCase)) continue;

                        var detected = line[(idx + 1)..].Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(detected) && Directory.Exists(detected))
                        {
                            LazerDataDir = detected;
                            detectedFromStorageIni = true;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Ignore unreadable storage.ini and fall back cleanly
                }
            }

            if (!detectedFromStorageIni && (string.IsNullOrWhiteSpace(LazerDataDir) || !Directory.Exists(LazerDataDir)))
            {
                LazerDataDir = defaultLazerDataDir;
            }
        }

        // 3. Detect osu!lazer executable
        if (OperatingSystem.IsLinux())
        {
            if (string.IsNullOrWhiteSpace(LazerExe) || !File.Exists(LazerExe))
                LazerExe = FindLinuxLauncher("osu-lazer");
        }
        else if (string.IsNullOrWhiteSpace(LazerExe) || !File.Exists(LazerExe))
        {
            string currentExe = Path.Combine(localAppData, "osulazer", "current", "osu!.exe");
            string rootExe = Path.Combine(localAppData, "osulazer", "osu!.exe");
            if (File.Exists(currentExe))
                LazerExe = currentExe;
            else if (File.Exists(rootExe))
                LazerExe = rootExe;
            else if (string.IsNullOrWhiteSpace(LazerExe))
                LazerExe = currentExe;
        }

        // 4. Resolve BackupDir / StagingDir / StateFile if empty
        string workBase = ResolveDefaultWorkBase(LazerDataDir, appData, localAppData);
        if (string.IsNullOrWhiteSpace(BackupDir))
            BackupDir = Path.Combine(workBase, "OsuDualSync_Backups");
        if (string.IsNullOrWhiteSpace(StagingDir))
            StagingDir = Path.Combine(workBase, "OsuDualSync_Staging");
        if (string.IsNullOrWhiteSpace(StateFile))
            StateFile = Path.Combine(workBase, "OsuDualSync_state.json");

        // 5. Clamp numeric settings to safe bounds
        NormalizeValues();
    }

    public void NormalizeValues()
    {
        if (!Enum.IsDefined(LazerToStableMode))
            LazerToStableMode = LazerToStableBeatmapMode.Hardlink;
        MaxBackupsToKeep = Math.Max(1, MaxBackupsToKeep);
        MaxLazerCliBatchFiles = Math.Max(2, MaxLazerCliBatchFiles);
        LazerIpcWaitSeconds = Math.Max(0, LazerIpcWaitSeconds);
        MaxReplaySendAttempts = Math.Max(1, MaxReplaySendAttempts);
    }

    public SyncConfig Clone()
    {
        return new SyncConfig
        {
            StableDir = StableDir,
            StableExe = StableExe,
            LazerDataDir = LazerDataDir,
            LazerExe = LazerExe,
            BackupDir = BackupDir,
            StagingDir = StagingDir,
            StateFile = StateFile,
            SyncBeatmapsLazerToStable = SyncBeatmapsLazerToStable,
            LazerToStableMode = LazerToStableMode,
            SyncBeatmapsStableToLazer = SyncBeatmapsStableToLazer,
            SyncScoresStableToLazer = SyncScoresStableToLazer,
            OnlySyncScoresInScoresDb = OnlySyncScoresInScoresDb,
            SyncCollectionsLazerToStable = SyncCollectionsLazerToStable,
            SyncCollectionsStableToLazer = SyncCollectionsStableToLazer,
            MaxBackupsToKeep = MaxBackupsToKeep,
            MaxLazerCliBatchFiles = MaxLazerCliBatchFiles,
            LazerIpcWaitSeconds = LazerIpcWaitSeconds,
            MaxReplaySendAttempts = MaxReplaySendAttempts,
        };
    }

    public static string ResolveDefaultWorkBase(string lazerDataDir, string appData, string localAppData)
    {
        // Keep staging/backups beside custom LazerDataDir (same volume) unless LazerDataDir lives in %APPDATA%\osu
        if (!string.IsNullOrWhiteSpace(lazerDataDir))
        {
            string fullLazer = Path.GetFullPath(lazerDataDir).TrimEnd(Path.DirectorySeparatorChar);
            string defaultRoaming = Path.GetFullPath(Path.Combine(appData, "osu")).TrimEnd(Path.DirectorySeparatorChar);
            if (!fullLazer.Equals(defaultRoaming, HardlinkHelper.PathComparison))
            {
                string? parent = Path.GetDirectoryName(fullLazer);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                    return parent;
            }
        }

        return Path.Combine(localAppData, "OsuDualSync");
    }

    private static bool IsValidStableDir(string dir)
    {
        return Directory.Exists(dir)
               && (File.Exists(Path.Combine(dir, "osu!.db")) || File.Exists(Path.Combine(dir, "osu!.exe")));
    }

    private static string? DetectStableDirectory(string localAppData)
    {
        if (OperatingSystem.IsLinux())
        {
            string pathFile = Path.Combine(localAppData, "osuconfig", "osupath");
            if (File.Exists(pathFile))
            {
                string dir = File.ReadAllText(pathFile).Trim();
                if (Path.IsPathFullyQualified(dir) && IsValidStableDir(dir))
                    return dir;
            }
            return Path.Combine(localAppData, "osu-wine", "osu!");
        }

        // Try Windows protocol handler registry keys first (works regardless of install drive/folder)
        if (OperatingSystem.IsWindows())
        {
            foreach (var candidate in ReadStableExeFromRegistry())
            {
                var dir = Path.GetDirectoryName(candidate);
                if (!string.IsNullOrWhiteSpace(dir) && IsValidStableDir(dir))
                    return dir;
            }
        }

        // Fallback to common default installation paths
        string[] commonDirs =
        {
            Path.Combine(localAppData, "osu!"),
            @"C:\osu!",
            @"D:\osu!",
            @"E:\osu!",
        };

        foreach (var dir in commonDirs)
        {
            if (IsValidStableDir(dir))
                return dir;
        }

        return null;
    }

    internal static bool IsLinuxLauncher(string path)
    {
        const UnixFileMode executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return OperatingSystem.IsLinux() && Path.IsPathFullyQualified(path) && File.Exists(path)
            && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && (File.GetUnixFileMode(path) & executable) != 0;
    }

    internal static string FindLinuxLauncher(string name)
    {
        string userBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        return dirs.Append(userBin).Where(Path.IsPathFullyQualified)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(IsLinuxLauncher) ?? name;
    }

    private static IEnumerable<string> ReadStableExeFromRegistry()
    {
        const uint HKEY_CLASSES_ROOT = 0x80000000;
        const uint HKEY_CURRENT_USER = 0x80000001;

        var rawCommands = new[]
        {
            TryReadRegString(HKEY_CURRENT_USER, @"Software\Classes\osu\shell\open\command", null),
            TryReadRegString(HKEY_CLASSES_ROOT, @"osu\shell\open\command", null),
        };

        foreach (var raw in rawCommands)
        {
            string? exe = ExtractExePathFromCommand(raw);
            if (!string.IsNullOrEmpty(exe)
                && !exe.Contains("osulazer", StringComparison.OrdinalIgnoreCase)
                && File.Exists(exe))
            {
                yield return exe;
            }
        }
    }

    public static string? ExtractExePathFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
                return trimmed[1..endQuote];
        }

        int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
            return trimmed[..(exeIdx + 4)].Trim('"');

        return null;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValueW(
        IntPtr hkey,
        string? lpSubKey,
        string? lpValue,
        uint dwFlags,
        out uint pdwType,
        StringBuilder? pvData,
        ref uint pcbData);

    private static string? TryReadRegString(uint rootKey, string subKey, string? valueName)
    {
        const uint RRF_RT_REG_SZ = 0x00000002;
        const uint RRF_RT_REG_EXPAND_SZ = 0x00000004;
        uint flags = RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ;
        uint size = 0;

        IntPtr hKey = unchecked((IntPtr)(int)rootKey);
        int res = RegGetValueW(hKey, subKey, valueName, flags, out _, null, ref size);
        if (res != 0 || size == 0) return null;

        var sb = new StringBuilder((int)(size / 2) + 1);
        res = RegGetValueW(hKey, subKey, valueName, flags, out _, sb, ref size);
        return res == 0 ? sb.ToString() : null;
    }
}

public sealed class SyncState
{
    public Dictionary<string, string> LazerSetToStableFolder { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SentReplaySha256 { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ReplaySendAttempts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? LastSyncUtc { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public int GetReplaySendAttempts(string sha256)
    {
        if (ReplaySendAttempts.TryGetValue(sha256, out int attempts))
            return attempts;
        return SentReplaySha256.Contains(sha256) ? 1 : 0;
    }

    public int ClearSentReplays()
    {
        var unique = new HashSet<string>(SentReplaySha256, StringComparer.OrdinalIgnoreCase);
        foreach (var k in ReplaySendAttempts.Keys)
            unique.Add(k);

        SentReplaySha256.Clear();
        ReplaySendAttempts.Clear();
        return unique.Count;
    }

    public static SyncState Load(string path, Action<string>? onWarning = null)
        => Load(path, onWarning, readOnly: false);

    internal static SyncState Load(string path, Action<string>? onWarning, bool readOnly)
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
            loaded.ReplaySendAttempts = new Dictionary<string, int>(
                loaded.ReplaySendAttempts ?? new(), StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch (Exception ex)
        {
            if (readOnly) throw;
            string corruptPath = path + ".corrupt";
            try { File.Copy(path, corruptPath, overwrite: true); } catch { }
            (onWarning ?? Console.Error.WriteLine)(
                $"[警告] 狀態檔 {path} 損毀（{ex.Message}），已保留損毀副本於 {corruptPath} 並重設為空白狀態。");
            return new SyncState();
        }
    }

    public void Save(string path)
    {
        LastSyncUtc = DateTimeOffset.UtcNow;
        SyncConfig.WriteTextAtomically(path, JsonSerializer.Serialize(this, JsonOpts));
    }
}
