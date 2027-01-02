using FileTypeChecker.Extensions;
using GottaManagePlus.Models;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Models.System;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ModServices;

public sealed class ResourceInstaller(ILogger logger, GameEnvironmentController gameEnvironmentController)
{
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _gameEnvironmentController = gameEnvironmentController;
    private readonly PatcherIndexManager _patcherIndexManager = new(logger, gameEnvironmentController);

    /// <summary>
    /// Installs the mod into the assigned folder and attempts to install a metadata file inside too.
    /// </summary>
    /// <param name="modRootPath">The root path of the mod's folder.</param>
    /// <param name="manifest">The manifest to receive a new metadata.</param>
    /// <returns>The result of the resource installation.</returns>
    public Result InstallResources(
        string modRootPath,
        ModManifest manifest)
    {
        var modRootFullPath = Path.GetFullPath(modRootPath);

        var createdItems = new List<(string Path, bool IsDirectory)>();
        var backedUpItems = new List<(string OriginalPath, string BackupPath, bool IsDirectory)>();
        var registeredPatchers = new List<string>();
        TemporaryDirectoryInfo? backupTemp = null;

        try
        {
            _logger.Information("Initializing metadata and installation...");

            var gameRoot = _gameEnvironmentController.CurrentEnvironment!.RootPath.BasePath;

            // Setup Plugin requirements.
            var pluginDir = _gameEnvironmentController.SearchAbsolutePath(Constants.BepInExFolderName,
                Constants.PluginsFolder, manifest.ToString());
            var patcherDir = _gameEnvironmentController.SearchAbsolutePath(Constants.BepInExFolderName,
                Constants.PatchersFolder);

            // Setup metadata.
            manifest.Metadata.Activated = true;

            // LastUpdateTime Setup
            var dateTime = DateTime.Now;
            manifest.Metadata.LastUpdateDate = new DateOnly(dateTime.Year, dateTime.Month, dateTime.Day);

            var resources = manifest.GetAllResources(_gameEnvironmentController, modRootFullPath);

            backupTemp = _gameEnvironmentController.CreateTempSubdirectory(_logger);
            var backupRoot = backupTemp.DirectoryInfo.FullName;

            if (Directory.Exists(pluginDir))
            {
                var pluginBackup = Path.Combine(backupRoot, "plugin_dir");
                new DirectoryInfo(pluginDir).MoveTo(pluginBackup);
                backedUpItems.Add((pluginDir, pluginBackup, true));
            }

            Directory.CreateDirectory(pluginDir);
            Directory.CreateDirectory(patcherDir);

            manifest.Metadata.Path = null;
            manifest.Metadata.Thumbnail = null;

            // Thumbnail detection
            string? thumbnailSource = null;
            var gmpRootPath = Path.Combine(modRootFullPath, Constants.App_SpecialFolderForMods_Name);

            // Access the mod root and the internal .gmp folder to find a thumbnail image
            foreach (string candidatePath in
                Directory.EnumerateFiles(modRootFullPath, "thumbnail.*", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(gmpRootPath, "thumbnail.*", SearchOption.TopDirectoryOnly)))
            {
                using var stream = File.OpenRead(candidatePath);

                if (stream.IsImage())
                {
                    thumbnailSource = candidatePath;
                    break;
                }
            }

            foreach (var (assetType, resource) in resources)
            {
                switch (assetType)
                {
                    // Try to move directory asset to the right destination.
                    case ModManifestUtils.AssetType.Asset:
                        {
                            if (!Directory.Exists(resource.LocalPath) || string.IsNullOrEmpty(resource.Destination))
                            {
                                var message = !Path.EndsInDirectorySeparator(resource.LocalPath)
                                    ? $"Skipped asset '{resource}' due to localPath being a file, not a directory."
                                    : $"Skipped asset '{resource}' for lacking path or destination.";
                                _logger.Warning("{msg}", message);
                                throw new InvalidOperationException("Asset does not contain a proper path. Check logs.");
                            }

                            Directory.CreateDirectory(resource.Destination);

                            var movedAssetPath = resource.MovedAsset;
                            var targetAbsolute = _gameEnvironmentController.SearchAbsolutePath(movedAssetPath);

                            if (Directory.Exists(targetAbsolute))
                            {
                                var targetBackup = Path.Combine(backupRoot, $"asset_{backedUpItems.Count:D3}");
                                new DirectoryInfo(targetAbsolute).MoveTo(targetBackup);
                                backedUpItems.Add((targetAbsolute, targetBackup, true));
                            }
                            else if (File.Exists(targetAbsolute))
                            {
                                var targetBackup = Path.Combine(backupRoot, $"asset_{backedUpItems.Count:D3}");
                                File.Move(targetAbsolute, targetBackup);
                                backedUpItems.Add((targetAbsolute, targetBackup, false));
                            }

                            // Then move the asset.
                            _logger.Information("Moved {localPath} to {newDir}", resource.LocalPath, movedAssetPath);
                            new DirectoryInfo(resource.LocalPath).AtomicallyMoveTo(targetAbsolute);
                            createdItems.Add((targetAbsolute, true));
                            break;
                        }

                    // Move the plugin to the new directory.
                    case ModManifestUtils.AssetType.Plugin:
                        {
                            if (!File.Exists(resource.LocalPath)) break;

                            var relativePath = Path.GetRelativePath(modRootFullPath, resource.LocalPath);
                            var pluginDestinationPath = Path.Combine(pluginDir, relativePath);
                            var pluginDestinationDirectory = Path.GetDirectoryName(pluginDestinationPath);
                            if (!string.IsNullOrEmpty(pluginDestinationDirectory))
                                Directory.CreateDirectory(pluginDestinationDirectory);

                            BackupFileIfExists(pluginDestinationPath, backupRoot, backedUpItems);
                            _logger.Information("Moved {localPath} to {newDir}", resource.LocalPath, pluginDestinationPath);
                            File.Move(resource.LocalPath, pluginDestinationPath, true);
                            createdItems.Add((pluginDestinationPath, false));
                            break;
                        }

                    // Move the patcher to the right directory.
                    case ModManifestUtils.AssetType.Patcher:
                        {
                            if (!File.Exists(resource.LocalPath)) break;

                            var manifestRelativePath = Path.GetRelativePath(modRootFullPath, resource.LocalPath);
                            var patcherRelativePath = PatcherIndexManager.GetPatcherInstallRelativePath(manifestRelativePath);
                            var patcherDestinationPath = Path.Combine(patcherDir,
                                patcherRelativePath.Replace('/', Path.DirectorySeparatorChar));
                            var patcherDestinationDirectory = Path.GetDirectoryName(patcherDestinationPath);
                            if (!string.IsNullOrEmpty(patcherDestinationDirectory))
                                Directory.CreateDirectory(patcherDestinationDirectory);

                            BackupFileIfExists(patcherDestinationPath, backupRoot, backedUpItems);
                            _logger.Information("Moved {localPath} to {newDir}", resource.LocalPath, patcherDestinationPath);
                            File.Move(resource.LocalPath, patcherDestinationPath, true);
                            createdItems.Add((patcherDestinationPath, false));

                            _patcherIndexManager.RegisterPatcher(manifest, patcherRelativePath);
                            registeredPatchers.Add(patcherRelativePath);
                            break;
                        }

                    default:
                        throw new InvalidOperationException("Invalid AssetType value.");
                }
            }

            // Move the internal .gmp folder to the right place.
            if (!Directory.Exists(gmpRootPath))
                throw new InvalidOperationException("The mod is missing its internal .gmp metadata folder.");

            var gmpDestinationPath = _gameEnvironmentController.SearchAbsolutePath(
                pluginDir, Constants.App_SpecialFolderForMods_Name);

            DirectoryUtils.AtomicallyMoveTo(gmpRootPath, gmpDestinationPath);
            createdItems.Add((gmpDestinationPath, true));

            manifest.Metadata.Path = manifest.GetMetadataFilePath(_gameEnvironmentController);
            manifest.SaveMetadataToDisk(_gameEnvironmentController, _logger);

            if (thumbnailSource != null)
            {
                try
                {
                    var gmpDir = Path.GetDirectoryName(manifest.Metadata.Path);
                    if (!string.IsNullOrEmpty(gmpDir))
                    {
                        var relocatedThumbnail = Path.Combine(gmpDir, Path.GetFileName(thumbnailSource));
                        var sourceToCopy = File.Exists(relocatedThumbnail) ? relocatedThumbnail : thumbnailSource;
                        if (File.Exists(sourceToCopy))
                        {
                            var thumbnailDest = Path.Combine(gmpDir, Path.GetFileName(sourceToCopy));
                            if (!string.Equals(Path.GetFullPath(sourceToCopy), Path.GetFullPath(thumbnailDest),
                                    StringComparison.OrdinalIgnoreCase))
                                File.Copy(sourceToCopy, thumbnailDest, true);
                            manifest.Metadata.Thumbnail = manifest.Metadata.DetermineImageThroughCheck();
                        }
                    }
                }
                catch (Exception thumbEx)
                {
                    _logger.Warning(thumbEx, "Failed to copy mod thumbnail.");
                }
            }

            _logger.Information("Resource Installation completed!");
            return Result.Success();
        }
        catch (Exception e)
        {
            _logger.Error(e, "Error during mod installation.");

            foreach (var patcher in registeredPatchers)
            {
                try
                {
                    _patcherIndexManager.UnregisterPatcher(manifest, patcher);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to unregister patcher '{Patcher}' during rollback.", patcher);
                }
            }

            for (var i = createdItems.Count - 1; i >= 0; i--)
            {
                var item = createdItems[i];
                try
                {
                    if (item.IsDirectory)
                    {
                        if (Directory.Exists(item.Path)) Directory.Delete(item.Path, true);
                        else if (File.Exists(item.Path)) File.Delete(item.Path);
                    }
                    else if (File.Exists(item.Path))
                    {
                        File.Delete(item.Path);
                    }
                }
                catch (Exception rollbackEx)
                {
                    _logger.Error(rollbackEx, "Failed to rollback file/directory: '{path}'", item.Path);
                }
            }

            // Restore backed up items in reverse order to maintain original structure.
            foreach (var (originalPath, backupPath, isDirectory) in backedUpItems)
            {
                try
                {
                    if (isDirectory)
                    {
                        if (Directory.Exists(originalPath)) Directory.Delete(originalPath, true);
                        if (Directory.Exists(backupPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                            new DirectoryInfo(backupPath).MoveTo(originalPath);
                        }
                    }
                    else
                    {
                        if (File.Exists(originalPath)) File.Delete(originalPath);
                        if (File.Exists(backupPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                            File.Move(backupPath, originalPath, true);
                        }
                    }
                }
                catch (Exception restoreEx)
                {
                    _logger.Error(restoreEx, "Failed to restore '{path}' during rollback.", originalPath);
                }
            }

            return Result.Failure(e.Message);
        }
        finally
        {
            backupTemp?.Dispose();
        }
    }

    /// <summary>
    /// Backs up a file or directory if it exists.
    /// </summary>
    private void BackupFileIfExists(string destinationPath, string backupRoot,
        List<(string OriginalPath, string BackupPath, bool IsDirectory)> backedUpItems)
    {
        if (!File.Exists(destinationPath) && !Directory.Exists(destinationPath)) return;
        var backupPath = Path.Combine(backupRoot, $"file_{backedUpItems.Count:D3}");
        if (Directory.Exists(destinationPath))
        {
            new DirectoryInfo(destinationPath).MoveTo(backupPath);
            backedUpItems.Add((destinationPath, backupPath, true));
        }
        else
        {
            File.Move(destinationPath, backupPath);
            backedUpItems.Add((destinationPath, backupPath, false));
        }
        _logger.Debug("Backed up existing '{Destination}' to '{Backup}'.", destinationPath, backupPath);
    }
}
