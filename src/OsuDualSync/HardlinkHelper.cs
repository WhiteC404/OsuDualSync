using System.Runtime.InteropServices;
using System.Text;

namespace OsuDualSync;

public static class HardlinkHelper
{
    internal static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static StringComparer PathComparer => StringComparer.FromComparison(PathComparison);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existingPath, string destPath);

    /// <summary>
    /// Creates a hardlink or falls back to File.Copy (e.g., across filesystems).
    /// Returns true if a hardlink was created, false if copied as fallback.
    /// </summary>
    public static bool LinkOrCopy(string existingPath, string destPath)
    {
        if (OperatingSystem.IsLinux() && new FileInfo(existingPath).LinkTarget != null)
            throw new IOException($"拒絕連結或複製符號連結：{existingPath}");

        var parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        if (File.Exists(destPath))
            return true;

        if (OperatingSystem.IsWindows()
            ? CreateHardLinkW(destPath, existingPath, IntPtr.Zero)
            : Link(existingPath, destPath) == 0)
            return true;

        File.Copy(existingPath, destPath, overwrite: false);
        return false;
    }

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // Stable uses Windows filenames even under Wine.
    private static char SanitizeChar(char c) => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c;

    public static string SanitizeFileName(string? input, int maxLength = 120)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "untitled";

        maxLength = Math.Max(1, maxLength);
        var chars = input.Select(SanitizeChar).ToArray();
        var cleaned = new string(chars).Trim().TrimEnd('.', ' ');
        cleaned = TruncateSafe(cleaned, maxLength).Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
            return "untitled";

        if (IsReservedWindowsName(cleaned))
        {
            cleaned = "_" + cleaned;
            cleaned = TruncateSafe(cleaned, maxLength).Trim().TrimEnd('.', ' ');
        }

        return string.IsNullOrWhiteSpace(cleaned) ? "untitled" : cleaned;
    }

    /// <summary>
    /// Validates and sanitizes each segment of a relative asset path from a beatmap archive/database.
    /// Rejects path traversal ("..") and drive-rooted prefixes (e.g. "C:\..."), while sanitizing
    /// Windows-illegal filename characters (including ':'), trailing dots/spaces, and reserved device names.
    /// </summary>
    public static bool TrySanitizeRelativePath(string? relativePath, out string sanitized)
        => TrySanitizeRelativePath(relativePath, out sanitized, out _);

    internal static bool TrySanitizeRelativePath(string? relativePath, out string sanitized, out bool tooLong)
    {
        sanitized = string.Empty;
        tooLong = false;
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        if (OperatingSystem.IsWindows())
            relativePath = relativePath.TrimStart('/', '\\');
        else if (relativePath[0] is '/' or '\\')
            return false;

        // Reject drive-rooted or drive-relative prefixes such as "C:\foo" or "C:foo"
        if (relativePath.Length >= 2 && relativePath[1] == ':' && char.IsAsciiLetter(relativePath[0]))
            return false;

        var rawSegments = relativePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(rawSegments.Length);

        foreach (var rawSeg in rawSegments)
        {
            if (rawSeg == ".")
                continue;
            if (rawSeg == "..")
                return false; // Path traversal attempt

            var chars = rawSeg.Select(SanitizeChar).ToArray();
            string seg = new string(chars).TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(seg) || seg is "." or "..")
                return false;

            if (IsReservedWindowsName(seg))
                seg = "_" + seg;

            if (OperatingSystem.IsLinux() && Encoding.UTF8.GetByteCount(seg) > 255)
            {
                tooLong = true;
                return false;
            }

            cleanSegments.Add(seg);
        }

        if (cleanSegments.Count == 0)
            return false;

        sanitized = string.Join(Path.DirectorySeparatorChar, cleanSegments);
        return true;
    }

    private static bool IsReservedWindowsName(string name)
    {
        int dotIdx = name.IndexOf('.');
        string stem = (dotIdx >= 0 ? name[..dotIdx] : name).TrimEnd();
        return ReservedWindowsNames.Contains(stem);
    }

    private static string TruncateSafe(string value, int maxLength)
    {
        int cut = Math.Min(value.Length, maxLength);
        // Leave room within Linux's 255-byte component limit for the .osz temporary suffix.
        if (OperatingSystem.IsLinux() && Encoding.UTF8.GetByteCount(value.AsSpan(0, cut)) > 200)
            Encoding.UTF8.GetEncoder().Convert(value.AsSpan(0, cut), stackalloc byte[200], true, out cut, out _, out _);
        if (cut < value.Length && cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;

        return cut > 0 ? value[..cut] : string.Empty;
    }
}
