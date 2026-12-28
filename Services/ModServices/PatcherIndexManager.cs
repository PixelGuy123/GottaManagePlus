using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ModServices;

/// <summary>
/// Manages the .index system for patchers in the BepInEx/patchers folder.
/// This allows multiple mods to share the same patcher file without conflicts.
/// </summary>
/// <remarks>
/// Each index file (one per manifest + patcher relative path) stores the normalized
/// relative patcher path. A patcher is still in use while any index file references it.
/// </remarks>
public sealed class PatcherIndexManager(ILogger logger, GameEnvironmentController controller)
{
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _controller = controller;

    /// <summary>
    /// Gets the path to the .index folder inside the Patchers directory.
    /// </summary>
    public string GetIndexFolderPath() =>
        _controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PatchersFolder, Constants.PatchersIndexFolder);

    /// <summary>
    /// Ensures the .index folder exists.
    /// </summary>
    public void EnsureIndexFolderExists()
    {
        var indexFolder = GetIndexFolderPath();
        DirectoryUtils.GetOrCreate(indexFolder);
    }

    /// <summary>
    /// Normalizes a patcher relative path to a forward-slash, path relative to the patchers folder.
    /// </summary>
    public static string NormalizePatcherPath(string patcherRelativePath) =>
        patcherRelativePath.Replace('\\', '/').TrimStart('/');

    /// <summary>
    /// Converts a patcher path as written in a manifest (relative to the mod root, e.g.
    /// <c>BepInEx/patchers/MyPatcher.dll</c>) into a path relative to the <c>BepInEx/patchers</c> folder.
    /// Manifest entries that are already relative to the patchers folder are left unchanged.
    /// </summary>
    public static string GetPatcherInstallRelativePath(string manifestPatcherPath)
    {
        var normalized = NormalizePatcherPath(manifestPatcherPath);
        const string patchersPrefix = Constants.BepInExFolderName + "/" + Constants.PatchersFolder + "/";
        if (normalized.StartsWith(patchersPrefix, StringComparison.OrdinalIgnoreCase))
            normalized = normalized[patchersPrefix.Length..];
        return NormalizePatcherPath(normalized);
    }

    private static string ToFileSafe(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => c == '/' || c == '\\' || invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    /// <summary>
    /// Generates a unique index file name for a patcher based on the manifest.
    /// </summary>
    /// <param name="manifest">The mod manifest.</param>
    /// <param name="patcherRelativePath">The relative patcher path (e.g. "Sub/MyPatcher.dll").</param>
    /// <returns>The index file name (e.g., "MyMod_abcd1234_Sub_MyPatcher.dll.txt").</returns>
    public string GetIndexFileName(ModManifest manifest, string patcherRelativePath)
    {
        var safeManifestName = PathUtils.TurnFileNameLegal(manifest.ToString());
        var safePatcherName = ToFileSafe(NormalizePatcherPath(patcherRelativePath));
        return $"{safeManifestName}_{safePatcherName}.txt";
    }

    /// <summary>
    /// Registers a patcher for the manifest. Registration is idempotent per manifest/patcher.
    /// </summary>
    /// <param name="manifest">The mod manifest requesting the patcher.</param>
    /// <param name="patcherRelativePath">The relative path of the patcher file inside the patchers folder.</param>
    /// <returns>The normalized relative patcher path.</returns>
    public string RegisterPatcher(ModManifest manifest, string patcherRelativePath)
    {
        EnsureIndexFolderExists();

        var normalized = GetPatcherInstallRelativePath(patcherRelativePath);
        var indexFilePath = Path.Combine(GetIndexFolderPath(), GetIndexFileName(manifest, normalized));
        File.WriteAllText(indexFilePath, normalized);
        _logger.Debug("Registered patcher '{Patcher}' for manifest '{Manifest}'", normalized, manifest);
        return normalized;
    }

    /// <summary>
    /// Unregisters a patcher for the manifest.
    /// </summary>
    /// <param name="manifest">The mod manifest releasing the patcher.</param>
    /// <param name="patcherRelativePath">The relative path of the patcher file.</param>
    /// <returns>
    /// <see langword="true"/> if no mod uses the patcher anymore (the file can be deleted);
    /// <see langword="false"/> if other mods still use this patcher.
    /// </returns>
    public bool UnregisterPatcher(ModManifest manifest, string patcherRelativePath)
    {
        var normalized = GetPatcherInstallRelativePath(patcherRelativePath);
        var indexFilePath = Path.Combine(GetIndexFolderPath(), GetIndexFileName(manifest, normalized));

        try
        {
            if (File.Exists(indexFilePath))
                File.Delete(indexFilePath);
            else
                _logger.Warning("Index file for '{Patcher}' does not exist, nothing to unregister", normalized);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to unregister patcher index file '{Path}'.", indexFilePath);
        }

        var remaining = GetPatcherUsageCount(normalized);
        _logger.Information("Patcher '{Patcher}' usage after unregister: {Count}", normalized, remaining);
        return remaining == 0;
    }

    /// <summary>
    /// Checks if a patcher is currently in use by any mod.
    /// </summary>
    /// <param name="patcherRelativePath">The relative path of the patcher file.</param>
    /// <returns><see langword="true"/> if the patcher is in use; otherwise, <see langword="false"/>.</returns>
    public bool IsPatcherInUse(string patcherRelativePath) =>
        GetPatcherUsageCount(patcherRelativePath) > 0;

    /// <summary>
    /// Gets the total number of index entries using a specific patcher.
    /// </summary>
    /// <param name="patcherRelativePath">The relative path of the patcher file.</param>
    /// <returns>The number of mods using this patcher, or 0 if not found.</returns>
    public int GetPatcherUsageCount(string patcherRelativePath)
    {
        var indexFolder = GetIndexFolderPath();
        if (!Directory.Exists(indexFolder))
            return 0;

        var normalized = GetPatcherInstallRelativePath(patcherRelativePath);
        var legacySuffix = $"_{ToFileSafe(normalized)}.txt";
        var totalCount = 0;

        foreach (var indexFile in Directory.EnumerateFiles(indexFolder, "*.txt"))
        {
            try
            {
                var content = File.ReadAllText(indexFile).Trim();
                if (string.Equals(NormalizePatcherPath(content), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    totalCount++;
                }
                else if (int.TryParse(content, out var legacyCount) && legacyCount > 0 &&
                         Path.GetFileName(indexFile).EndsWith(legacySuffix, StringComparison.OrdinalIgnoreCase))
                {
                    // Legacy counter format (pre-relative-path index files).
                    totalCount += legacyCount;
                }
            }
            catch (Exception e)
            {
                _logger.Warning(e, "Failed to read patcher index file '{Path}'.", indexFile);
            }
        }

        return totalCount;
    }
}
