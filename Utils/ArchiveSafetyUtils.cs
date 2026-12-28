namespace GottaManagePlus.Utils;

/// <summary>
/// Utilities for validating archive entry paths before extracting them to disk.
/// Prevents "zip slip" path traversal attacks.
/// </summary>
public static class ArchiveSafetyUtils
{
    /// <summary>
    /// Resolves an archive entry key against a base directory and throws if it would
    /// escape that directory.
    /// </summary>
    public static string GetSafeEntryPath(string baseDirectory, string zipEntryKey)
    {
        if (string.IsNullOrWhiteSpace(zipEntryKey))
            throw new InvalidDataException("Archive entry has an empty key.");

        // Normalize separators so both / and \ are handled on every platform.
        var normalizedKey = zipEntryKey.Replace('\\', '/');

        if (normalizedKey.StartsWith('/') || Path.IsPathRooted(normalizedKey) ||
            normalizedKey.Contains(':'))
            throw new InvalidDataException($"Archive entry '{zipEntryKey}' uses an absolute or invalid path.");

        var baseFullPath = Path.GetFullPath(baseDirectory);
        var baseWithSeparator = baseFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                Path.DirectorySeparatorChar;

        var candidate = Path.GetFullPath(Path.Combine(baseFullPath,
            normalizedKey.Replace('/', Path.DirectorySeparatorChar)));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!candidate.StartsWith(baseWithSeparator, comparison) &&
            !candidate.Equals(baseFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), comparison))
            throw new InvalidDataException($"Archive entry '{zipEntryKey}' attempts to escape the destination directory.");

        return candidate;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the archive entry key is safe to extract
    /// under <paramref name="baseDirectory"/>.
    /// </summary>
    public static bool IsEntryPathSafe(string baseDirectory, string? zipEntryKey)
    {
        if (string.IsNullOrWhiteSpace(zipEntryKey)) return false;
        try
        {
            _ = GetSafeEntryPath(baseDirectory, zipEntryKey);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
