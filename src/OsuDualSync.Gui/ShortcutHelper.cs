using System.IO;
using System.Runtime.InteropServices;

namespace OsuDualSync.Gui;

public static class ShortcutHelper
{
    public static List<string> CreateDesktopShortcuts(SyncConfig cfg, string launcherExePath)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string workingDir = Path.GetDirectoryName(launcherExePath) ?? AppContext.BaseDirectory;

        var created = new List<string>();

        string mainShortcut = Path.Combine(desktop, "OsuDualSync.lnk");
        CreateShortcut(
            mainShortcut,
            targetPath: launcherExePath,
            arguments: string.Empty,
            workingDirectory: workingDir,
            iconLocation: $"{launcherExePath},0",
            description: "OsuDualSync - osu!stable 與 osu!lazer 雙向同步啟動器");
        created.Add(mainShortcut);

        string stableShortcut = Path.Combine(desktop, "osu!stable (同步啟動).lnk");
        string stableIcon = File.Exists(cfg.StableExe) ? $"{cfg.StableExe},0" : $"{launcherExePath},0";
        CreateShortcut(
            stableShortcut,
            targetPath: launcherExePath,
            arguments: "--launch stable",
            workingDirectory: workingDir,
            iconLocation: stableIcon,
            description: "雙向同步後啟動 osu!stable");
        created.Add(stableShortcut);

        string lazerShortcut = Path.Combine(desktop, "osu!lazer (同步啟動).lnk");
        string lazerIcon = File.Exists(cfg.LazerExe) ? $"{cfg.LazerExe},0" : $"{launcherExePath},0";
        CreateShortcut(
            lazerShortcut,
            targetPath: launcherExePath,
            arguments: "--launch lazer",
            workingDirectory: workingDir,
            iconLocation: lazerIcon,
            description: "雙向同步後啟動 osu!lazer");
        created.Add(lazerShortcut);

        return created;
    }

    private static void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDirectory,
        string iconLocation,
        string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("找不到 WScript.Shell COM 元件，無法建立捷徑。");

        object? shellObj = null;
        object? shortcutObj = null;
        try
        {
            shellObj = Activator.CreateInstance(shellType)!;
            dynamic shell = shellObj;
            shortcutObj = shell.CreateShortcut(shortcutPath);
            dynamic shortcut = shortcutObj;
            shortcut.TargetPath = targetPath;
            shortcut.Arguments = arguments;
            shortcut.WorkingDirectory = workingDirectory;
            shortcut.IconLocation = iconLocation;
            shortcut.Description = description;
            shortcut.Save();
        }
        finally
        {
            if (shortcutObj != null && Marshal.IsComObject(shortcutObj))
                Marshal.FinalReleaseComObject(shortcutObj);
            if (shellObj != null && Marshal.IsComObject(shellObj))
                Marshal.FinalReleaseComObject(shellObj);
        }
    }
}
