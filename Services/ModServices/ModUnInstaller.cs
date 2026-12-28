using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Services.ProfileServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ModServices;

public sealed class ModUnInstaller(ILogger logger, ProfileManager profileManager, GameEnvironmentController controller)
{
    // ---- Private -----
    private readonly ILogger _logger = logger;
    private readonly ProfileManager _profileManager = profileManager;
    private readonly GameEnvironmentController _controller = controller;
    private readonly PatcherIndexManager _patcherIndexManager = new(logger, controller);

    // ---- Public ----
    /// <summary>
    /// Uninstalls a mod from the current environment and removes it from the active profile.
    /// </summary>
    /// <returns><see langword="true"/> if the mod was removed; otherwise <see langword="false"/>.</returns>
    public bool DeleteMod(ModManifest manifest, Action<ProfileMetadata>? afterRemovalCallback = null)
    {
        // Get the active profile.
        var profile = _profileManager.ActiveProfile;
        if (profile == null)
        {
            _logger.Warning("Active profile is null.");
            return false;
        }

        // Collect all directories/files to delete.
        var pluginDir = manifest.GetPluginDirectoryFromManifest(_controller);
        var assetDirs = new List<string>();
        foreach (var asset in manifest.Assets)
        {
            try
            {
                assetDirs.Add(_controller.SearchAbsolutePath(asset.MovedAsset));
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Skipping unsafe asset path '{Asset}' while uninstalling '{Mod}'.", asset.MovedAsset, manifest.Name);
            }
        }

        var patcherDir = _controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PatchersFolder);
        var patcherRelativePaths = manifest.Patchers
            .Select(p => PatcherIndexManager.GetPatcherInstallRelativePath(p.ToString()))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Create a temporary directory for backup.
        using var tempBackup = _controller.CreateTempSubdirectory(_logger);
        var backupRoot = tempBackup.DirectoryInfo.FullName;

        // === BACKUP PHASE ===
        // Copy all existing items into the temporary location.
        var backedUpDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // original -> backup
        var backedUpFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var backupCounter = 0;
        try
        {
            foreach (var dirPath in assetDirs.Append(pluginDir))
            {
                if (!Directory.Exists(dirPath))
                {
                    _logger.Warning("Directory '{DirPath}' does not exist. Skipping backup.", dirPath);
                    continue;
                }

                var backupDir = Path.Combine(backupRoot,
                    $"{backupCounter++:D3}_{Path.GetFileName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}");
                CopyDirectoryRecursively(dirPath, backupDir);
                backedUpDirs[dirPath] = backupDir;
                _logger.Debug("Backed up '{DirPath}' to '{BackupDir}'.", dirPath, backupDir);
            }

            foreach (var patcherRelative in patcherRelativePaths)
            {
                var patcherFullPath = Path.Combine(patcherDir,
                    patcherRelative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(patcherFullPath)) continue;

                var backupFile = Path.Combine(backupRoot,
                    $"{backupCounter++:D3}_{Path.GetFileName(patcherFullPath)}");
                File.Copy(patcherFullPath, backupFile, overwrite: true);
                backedUpFiles[patcherFullPath] = backupFile;
                _logger.Debug("Backed up patcher '{Patcher}' to '{Backup}'.", patcherFullPath, backupFile);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to backup mod files before deletion. Aborting deletion.");
            return false;
        }

        // === DELETION PHASE ===
        var deletionSucceeded = false;
        try
        {
            // Handle patcher files using the .index system
            if (Directory.Exists(patcherDir) && patcherRelativePaths.Count > 0)
            {
                foreach (var patcherRelative in patcherRelativePaths)
                {
                    var patcherFullPath = Path.Combine(patcherDir,
                        patcherRelative.Replace('/', Path.DirectorySeparatorChar));

                    // Unregister the patcher - returns true when no mod references it anymore.
                    var canDelete = _patcherIndexManager.UnregisterPatcher(manifest, patcherRelative);

                    if (canDelete && File.Exists(patcherFullPath))
                    {
                        _logger.Information("Deleted patcher file '{patcher}'", patcherFullPath);
                        File.Delete(patcherFullPath);
                    }
                    else if (!canDelete)
                    {
                        _logger.Information("Keeping patcher '{patcher}' as it is still used by other mods", patcherRelative);
                    }
                }
            }

            // Delete plugin directory.
            if (Directory.Exists(pluginDir))
            {
                Directory.Delete(pluginDir, true);
                _logger.Information("Deleted plugin directory '{dir}'.", pluginDir);
            }

            // Delete asset directories.
            foreach (var assetDir in assetDirs.Where(Directory.Exists))
            {
                Directory.Delete(assetDir, true);
                _logger.Information("Deleted asset directory '{dir}'.", assetDir);
            }

            deletionSucceeded = true;
            _logger.Information("Successfully deleted mod '{ManifestName}'.", manifest.Name);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Deletion of mod '{ManifestName}' failed. Attempting restore from backup.", manifest.Name);
        }

        // === POST DELETION PHASE ===
        if (!deletionSucceeded)
        {
            _logger.Information("Deletion didn't succeed! Restoring files/directories and patcher indexes...");

            // Restore patchers and their index registrations first.
            try
            {
                foreach (var patcherRelative in patcherRelativePaths)
                {
                    _patcherIndexManager.RegisterPatcher(manifest, patcherRelative);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to restore patcher indexes for '{ManifestName}'.", manifest.Name);
            }

            foreach (var (original, backup) in backedUpFiles)
            {
                try
                {
                    var parent = Path.GetDirectoryName(original);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(backup, original, overwrite: true);
                }
                catch (Exception restoreEx)
                {
                    _logger.Error(restoreEx, "Failed to restore patcher file '{Original}' from backup.", original);
                }
            }

            foreach (var (original, backup) in backedUpDirs)
            {
                try
                {
                    if (!Directory.Exists(backup))
                    {
                        _logger.Warning("Backup directory '{Backup}' missing. Cannot restore '{Original}'.", backup, original);
                        continue;
                    }

                    if (Directory.Exists(original)) Directory.Delete(original, true);
                    var parent = Path.GetDirectoryName(original);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    CopyDirectoryRecursively(backup, original);
                    _logger.Debug("Restored '{Original}' from backup.", original);
                }
                catch (Exception restoreEx)
                {
                    _logger.Error(restoreEx, "Failed to restore directory '{Original}' from backup.", original);
                }
            }

            // Profile still contains the manifest since it is only removed on success.
            return false;
        }

        // Remove the manifest from the active profile only after everything was deleted.
        profile.ModDataFiles.Remove(manifest);
        afterRemovalCallback?.Invoke(profile);
        return true;
    }

    // ---- Private Helpers ----
    private static void CopyDirectoryRecursively(string sourceDir, string destDir)
    {
        var source = new DirectoryInfo(sourceDir);
        var dest = new DirectoryInfo(destDir);

        if (!source.Exists)
            throw new DirectoryNotFoundException($"Source directory not found: {sourceDir}");

        dest.Create();

        // Copy files
        foreach (var file in source.GetFiles())
        {
            var destFile = Path.Combine(dest.FullName, file.Name);
            file.CopyTo(destFile, true);
        }

        // Copy subdirectories
        foreach (var subDir in source.GetDirectories())
        {
            var destSubDir = Path.Combine(dest.FullName, subDir.Name);
            CopyDirectoryRecursively(subDir.FullName, destSubDir);
        }
    }
}
