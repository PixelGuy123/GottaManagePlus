namespace GottaManagePlus.Utils;

/// <summary>
/// Validation helpers for profile names, which are also used as directory and file names.
/// </summary>
public static class ProfileNameUtils
{
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 100) return false;
        if (trimmed is "." or "..") return false;
        if (trimmed != name) return false; // disallow leading/trailing whitespace surprises
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':')) return false;
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;

        // Windows reserved device names (CON, PRN, AUX, NUL, COM1.., LPT1..)
        var baseName = trimmed.Split('.')[0];
        string[] reserved =
        [
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        ];
        return !reserved.Contains(baseName, StringComparer.OrdinalIgnoreCase);
    }
}
