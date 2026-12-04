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

        var invalid = Path.GetInvalidFileNameChars();
        var chars = input.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim().TrimEnd('.', ' ');
        if (cleaned.Length > maxLength)
            cleaned = cleaned[..maxLength].Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
            return "untitled";

        int dotIdx = cleaned.IndexOf('.');
        string stem = (dotIdx >= 0 ? cleaned[..dotIdx] : cleaned).TrimEnd();
        if (ReservedWindowsNames.Contains(stem))
        {
            cleaned = "_" + cleaned;
            if (cleaned.Length > maxLength)
                cleaned = cleaned[..maxLength].Trim().TrimEnd('.', ' ');
        }

        return string.IsNullOrWhiteSpace(cleaned) ? "untitled" : cleaned;
    }
}
