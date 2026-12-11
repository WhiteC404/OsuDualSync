using System.Runtime.InteropServices;

namespace OsuDualSync;

public static class HardlinkHelper
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// Creates an NTFS hardlink at destPath pointing to existingPath.
    /// Falls back to File.Copy if hardlink creation fails (e.g., cross-volume or >1023 links).
    /// Returns true if a hardlink was created, false if copied as fallback.
    /// </summary>
    public static bool LinkOrCopy(string existingPath, string destPath)
    {
        var parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        if (File.Exists(destPath))
            return true;

        if (CreateHardLinkW(destPath, existingPath, IntPtr.Zero))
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

    public static string SanitizeFileName(string? input, int maxLength = 120)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "untitled";

        maxLength = Math.Max(1, maxLength);
        var invalid = Path.GetInvalidFileNameChars();
        var chars = input.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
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
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        string trimmed = relativePath.TrimStart('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
            return false;

        // Reject drive-rooted or drive-relative prefixes such as "C:\foo" or "C:foo"
        if (trimmed.Length >= 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]))
            return false;

        var invalid = Path.GetInvalidFileNameChars();
        var rawSegments = trimmed.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(rawSegments.Length);

        foreach (var rawSeg in rawSegments)
        {
            if (rawSeg == ".")
                continue;
            if (rawSeg == "..")
                return false; // Path traversal attempt

            var chars = rawSeg.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            string seg = new string(chars).TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(seg) || seg is "." or "..")
                return false;

            if (IsReservedWindowsName(seg))
                seg = "_" + seg;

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
        if (value.Length <= maxLength)
            return value;

        int cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;

        return cut > 0 ? value[..cut] : string.Empty;
    }
}
