using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;
using SharpCompress.Archives;
using SharpCompress.Common;
using ProgressReport = GottaManagePlus.Models.ProgressReport;

namespace GottaManagePlus.Services.ProfileServices.Extractors;

/// <summary>
/// A class specialized in extracting the profile.
/// </summary>
public sealed class ProfileZipExtractor(ILogger logger)
{
    private readonly ILogger _logger = logger;
    
    /// <summary>
    /// Extracts a profile to its designated path. Usually used to extract profile's content back to the game's folder.
    /// </summary>
    /// <param name="metadata">The metadata to be used in the process.</param>
    /// <param name="profilePath">The folder containing the profile's zip and metadata.</param>
    /// <param name="extractToPath">The game root folder where the profile will be applied.</param>
    /// <param name="controller">The environment controller for path resolution.</param>
    /// <param name="progress">The progress to be reported</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <param name="previousProfile">The previously active profile (used to remove its assets).</param>
    /// <returns><see langword="true"/> on success; otherwise <see langword="false"/>.</returns>
    public async Task<bool> ExtractProfile(ProfileMetadata metadata, string profilePath, string extractToPath,
        GameEnvironmentController controller, IProgress<ProgressReport>? progress,
        CancellationToken cancellationToken = default, ProfileMetadata? previousProfile = null)
    {
        _logger.Information("Starting profile extraction for '{ProfileName}' from '{ProfilePath}' to '{ExtractToPath}'",
            metadata.Name, profilePath, extractToPath);

        if (!Directory.Exists(profilePath))
            throw new ArgumentException("Given profile path is not a directory.", nameof(profilePath));

        var zipFile = new FileInfo(controller.SearchAbsolutePath(
            profilePath, $"{metadata.Name}{Constants.ProfileDefaultExtension}"));

        if (!zipFile.Exists)
        {
            _logger.Warning("Zip file does not exist: {ZipFilePath}", zipFile.FullName);
            return false;
        }

        // All locations managed by profiles. They are backed up and replaced on a successful
        // switch, and restored if anything goes wrong.
        var managedPaths = new List<string>();
        void AddManaged(string path)
        {
            if (!managedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                managedPaths.Add(path);
        }

        AddManaged(controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PluginsFolder));
        AddManaged(controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.ConfigFolder));
        AddManaged(controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PatchersFolder));

        foreach (var profile in new[] { previousProfile, metadata })
        {
            if (profile == null) continue;
            foreach (var mod in profile.ModDataFiles)
            {
                foreach (var asset in mod.Assets)
                {
                    try
                    {
                        AddManaged(controller.SearchAbsolutePath(asset.MovedAsset));
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(ex, "Skipping unsafe asset path '{Asset}' while switching profiles.", asset.MovedAsset);
                    }
                }
            }
        }

        using var backupDir = controller.CreateTempSubdirectory(_logger);
        var backupRoot = backupDir.DirectoryInfo.FullName;
        var backedUpItems = new Dictionary<string, (string BackupPath, bool IsDirectory)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var temporaryDirectory = controller.CreateTempSubdirectory(_logger);
            var tempRoot = temporaryDirectory.DirectoryInfo.FullName;
            _logger.Information("Created temporary directory: {TempDir}", tempRoot);

            // Extract the zip content into the temporary directory (validating every entry).
            await using (var file = zipFile.OpenRead())
            using (var archive = ArchiveFactory.OpenArchive(file))
            {
                var entries = archive.Entries.ToList();
                var entriesSeen = 0;
                _logger.Information("Starting extraction of {EntryCount} entries from zip to temp dir", entries.Count);

                foreach (var archiveEntry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new ProgressReport(entriesSeen, entries.Count,
                        "Extracting", $"'{Path.GetFileName(archiveEntry.Key)}'..."));

                    if (string.IsNullOrWhiteSpace(archiveEntry.Key) || archiveEntry.Key == ".")
                    {
                        entriesSeen++;
                        continue;
                    }

                    // Validate against path traversal before letting SharpCompress write it.
                    _ = ArchiveSafetyUtils.GetSafeEntryPath(tempRoot, archiveEntry.Key!);

                    await archiveEntry.WriteToDirectoryAsync(tempRoot, new ExtractionOptions
                    {
                        ExtractFullPath = true,
                        Overwrite = true
                    }, cancellationToken);
                    entriesSeen++;
                }
            }
            _logger.Information("Extraction to temp dir completed");

            // ----- Backup managed directories/files (moves them out of the game folder) -----
            foreach (var managedPath in managedPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BackupItem(managedPath);
            }

            // ----- Move the extracted profile content into the game folder -----
            var tempInfo = new DirectoryInfo(tempRoot);
            var topDirectories = tempInfo.GetDirectories("*", SearchOption.TopDirectoryOnly)
                .Where(d => !d.Name.Equals(Constants.App_RootFolder, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var topFiles = tempInfo.GetFiles("*", SearchOption.TopDirectoryOnly);

            var moveTotal = topDirectories.Length + topFiles.Length;
            var moveDone = 0;
            foreach (var entry in topDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ProgressReport(++moveDone, moveTotal, "Extracting", $"Moving '{entry.Name}'."));
                var destinationPath = Path.Combine(extractToPath, entry.Name);
                _logger.Information("Moving '{EntryFullName}' to '{DestinationPath}'", entry.FullName, destinationPath);
                entry.AtomicallyMoveTo(destinationPath);
            }

            foreach (var fileEntry in topFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ProgressReport(++moveDone, moveTotal, "Extracting", $"Moving '{fileEntry.Name}'."));
                var destinationPath = Path.Combine(extractToPath, fileEntry.Name);
                if (Directory.Exists(destinationPath))
                    Directory.Delete(destinationPath, true);
                File.Move(fileEntry.FullName, destinationPath, overwrite: true);
            }
            _logger.Information("Moving completed");

            // Ensure the standard BepInEx folders exist even for an empty profile.
            Directory.CreateDirectory(controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PluginsFolder));
            Directory.CreateDirectory(controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.ConfigFolder));
            Directory.CreateDirectory(controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PatchersFolder));

            _logger.Information("Profile '{ProfileName}' extracted successfully!", metadata.Name);
            return true;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to extract the profile content. Rolling back...");
            RollbackManagedItems();
            _logger.Information("Rollback completed.");
            return false;
        }

        // ---------- Local functions ----------

        void BackupItem(string originalPath)
        {
            _logger.Information("Attempt to backup '{OriginalPath}'", originalPath);

            var isDirectory = Directory.Exists(originalPath);
            var isFile = File.Exists(originalPath);

            if (!isDirectory && !isFile)
                return;

            // Unique backup name to avoid collisions (e.g. two asset folders with the same name).
            var backupPath = Path.Combine(backupRoot,
                $"{backedUpItems.Count:D4}_{Path.GetFileName(originalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}");
            _logger.Information("Backing up into '{BackupPath}'", backupPath);

            Directory.CreateDirectory(backupRoot);
            if (isDirectory)
                new DirectoryInfo(originalPath).AtomicallyMoveTo(backupPath);
            else
                File.Move(originalPath, backupPath, overwrite: true);

            backedUpItems[originalPath] = (backupPath, isDirectory);
        }

        void RollbackManagedItems()
        {
            foreach (var originalPath in managedPaths)
            {
                try
                {
                    // Remove whatever the failed switch placed at the managed location.
                    if (Directory.Exists(originalPath))
                        Directory.Delete(originalPath, true);
                    else if (File.Exists(originalPath))
                        File.Delete(originalPath);

                    if (!backedUpItems.TryGetValue(originalPath, out var backup))
                        continue;

                    if (!Directory.Exists(backup.BackupPath) && !File.Exists(backup.BackupPath))
                    {
                        _logger.Warning("Backup is missing for '{OriginalPath}'.", originalPath);
                        continue;
                    }

                    var parent = Path.GetDirectoryName(originalPath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    if (backup.IsDirectory)
                        new DirectoryInfo(backup.BackupPath).AtomicallyMoveTo(originalPath);
                    else
                        File.Move(backup.BackupPath, originalPath, overwrite: true);

                    _logger.Information("Restored '{OriginalPath}' from backup.", originalPath);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to restore '{OriginalPath}' from backup during rollback.", originalPath);
                }
            }
        }
    }
}
