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

    public static string SanitizeFileName(string input, int maxLength = 120)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = input.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim().TrimEnd('.');
        if (cleaned.Length > maxLength)
            cleaned = cleaned[..maxLength].Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "untitled" : cleaned;
    }
}
