using Serilog;
using SharpCompress.Writers;
using SharpCompress.Common;
using System.Text;
using System.Text.Json;
using GottaManagePlus.Models;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using ModManifestContext = GottaManagePlus.Utils.SourceGenerators.ModManifestContext;
using ProgressReport = GottaManagePlus.Models.ProgressReport;

namespace GottaManagePlus.Services.ModServices;

public class ModArchiveGenerator(ILogger logger, GameEnvironmentController controller)
{
    // ---- Private ----
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _controller = controller;

    /// <summary>
    /// Generates a compressed archive (ZIP format) containing plugin files, asset directories, and a manifest file.
    /// </summary>
    /// <param name="pluginPaths">
    /// Array of absolute file paths to plugin files to be included in the archive.
    /// </param>
    /// <param name="assetPaths">
    /// Array of DestinedAsset objects containing LocalPath (source directory) and Destination (target relative path) pairs.
    /// </param>
    /// <param name="archiveDestination">
    /// Absolute file path where the generated archive will be saved (.zip recommended).
    /// </param>
    /// <param name="progress">
    /// Progress reporter for the archive generation process.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancellation token to cancel the operation.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the archive was successfully generated and written; otherwise, <see langword="false"/> if an exception occurred.
    /// </returns>
    public async Task<bool> GenerateArchive(string[] pluginPaths, DestinedAsset[] assetPaths, string archiveDestination, IProgress<ProgressReport> progress, CancellationToken cancellationToken)
    {
        var tempArchive = archiveDestination + ".tmp";
        try
        {
            // Validate that there are no duplicates.
            if (pluginPaths.HasDuplicate(StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("There is a duplicate element in the plugins array.", nameof(pluginPaths));
            if (assetPaths.HasDuplicate())
                throw new ArgumentException("There is a duplicate element in the assets array.", nameof(assetPaths));
            if (pluginPaths.Length == 0 && assetPaths.Length == 0)
                throw new ArgumentException("At least one plugin or asset folder is required.", nameof(pluginPaths));

            if (_controller.CurrentEnvironment == null)
                throw new InvalidOperationException("No valid game environment is set.");

            // Validate plugins first.
            var validPlugins = pluginPaths.Where(File.Exists).ToList();
            foreach (var missing in pluginPaths.Where(p => !File.Exists(p)))
                _logger.Warning("Plugin file '{plugin}' does not exist and will be skipped.", missing);

            // Validate asset folders and build a list aligned with the manifest assets.
            var validAssets = new List<(string OriginalPath, DestinedAsset ManifestAsset)>();
            var usedLocalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assetDir in assetPaths)
            {
                var localPath = assetDir.LocalPath.BasePath;
                var destination = assetDir.Destination is { } d ? d.BasePath : string.Empty;

                if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath))
                {
                    _logger.Warning("Asset local path does not exist: '{LocalPath}'. Skipping.", localPath);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(destination))
                {
                    _logger.Warning("Asset '{LocalPath}' has no destination. Skipping.", localPath);
                    continue;
                }

                string destinationAbsolute;
                try
                {
                    destinationAbsolute = _controller.SearchAbsolutePath(destination);
                }
                catch (Exception e)
                {
                    _logger.Warning(e, "Asset destination '{Destination}' is outside the game folder. Skipping.", destination);
                    continue;
                }

                if (!Directory.Exists(destinationAbsolute))
                {
                    _logger.Warning("Asset destination does not exist: '{Destination}'. Skipping.", destinationAbsolute);
                    continue;
                }

                var folderName = Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(folderName) || folderName is "." or "..")
                {
                    _logger.Warning("Asset '{LocalPath}' has an invalid folder name. Skipping.", localPath);
                    continue;
                }

                if (!usedLocalNames.Add(folderName))
                {
                    _logger.Warning("Asset folder name '{Name}' is duplicated. Skipping.", folderName);
                    continue;
                }

                validAssets.Add((localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), new DestinedAsset
                {
                    LocalPath = folderName,
                    Destination = _controller.SearchRelativePath(destinationAbsolute)
                }));
            }

            if (validPlugins.Count == 0 && validAssets.Count == 0)
                throw new InvalidOperationException("No valid plugin files or asset folders were provided.");

            // Create a new ModManifest instance.
            var modName = validPlugins.Count > 0
                ? Path.GetFileNameWithoutExtension(validPlugins[0])
                : Path.GetFileName(validAssets[0].OriginalPath);
            var manifest = new ModManifest
            {
                Guid = $"plus.manual.{Guid.NewGuid():N}",
                Name = string.IsNullOrWhiteSpace(modName) ? "ImportedMod" : modName,
                Version = "0.0.0",
                Author = "Unknown",
                Description = "A manually imported mod!",
                Plugins = [.. validPlugins.Select(p => (Models.System.OsPath)Path.GetFileName(p))],
                Assets = [.. validAssets.Select(a => a.ManifestAsset)]
            };

            var totalTasks = validPlugins.Count + validAssets.Count + 1; // +1 for manifest
            var completedTasks = 0;

            progress?.Report(new ProgressReport(completedTasks, totalTasks, "Archive", "Starting generation"));

            if (File.Exists(tempArchive)) File.Delete(tempArchive);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(archiveDestination))!);

            await using (var stream = new FileStream(tempArchive, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            await using (var writer = await WriterFactory.OpenAsyncWriter(stream, ArchiveType.Zip, WriterOptions.ForZip(), cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Add plugins (plus companion .xml/.pdb if present).
                foreach (var pluginOriginalPath in validPlugins)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var pluginNewPath = Path.GetFileName(pluginOriginalPath).Replace('\\', '/');
                    await writer.WriteAsync(pluginNewPath, pluginOriginalPath, cancellationToken: cancellationToken);
                    _logger.Information("Added plugin '{plugin}' to archive.", pluginOriginalPath);

                    foreach (var companionExtension in new[] { ".xml", ".pdb" })
                    {
                        var companionPath = Path.ChangeExtension(pluginOriginalPath, companionExtension);
                        if (!File.Exists(companionPath)) continue;
                        var companionKey = Path.GetFileName(companionPath).Replace('\\', '/');
                        await writer.WriteAsync(companionKey, companionPath, cancellationToken: cancellationToken);
                    }

                    completedTasks++;
                    progress?.Report(new ProgressReport(completedTasks, totalTasks, "Archive", $"Added plugin: {Path.GetFileName(pluginOriginalPath)}"));
                }

                // Add assets, preserving the "<LocalPath>/<relative file>" folder layout.
                foreach (var (assetOriginalPath, newDestinedAsset) in validAssets)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var assetName = newDestinedAsset.LocalPath.BasePath;
                    foreach (var file in Directory.EnumerateFiles(assetOriginalPath, "*", SearchOption.AllDirectories))
                    {
                        var relative = Path.GetRelativePath(assetOriginalPath, file).Replace('\\', '/');
                        var key = $"{assetName}/{relative}";
                        await writer.WriteAsync(key, file, cancellationToken: cancellationToken);
                    }

                    _logger.Information("Added asset directory '{dir}' to archive.", assetOriginalPath);
                    completedTasks++;
                    progress?.Report(new ProgressReport(completedTasks, totalTasks, "Archive", $"Added asset: {Path.GetFileName(assetOriginalPath)}"));
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Add manifest.
                var json = JsonSerializer.Serialize(manifest, ModManifestContext.Default.ModManifest);
                using (var jsonStream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    await writer.WriteAsync($"{Constants.App_SpecialFolderForMods_Name}/manifest.json", jsonStream, cancellationToken: cancellationToken);
                    _logger.Information("Added manifest to archive.");
                }

                // Add version metadata.
                var metadataFileName =
                    $"{Constants.ModSupportForGameVersionPreviewFilePrefixName}{_controller.CurrentEnvironment!.GameVersion}";

                using (var emptyStream = new MemoryStream())
                {
                    await writer.WriteAsync($"{Constants.App_SpecialFolderForMods_Name}/{metadataFileName}", emptyStream, cancellationToken: cancellationToken);
                    _logger.Information("Writing version metadata '{meta}'", metadataFileName);
                }

                completedTasks++;
                progress?.Report(new ProgressReport(completedTasks, totalTasks, "Archive", "Added manifest"));
            }

            // Only replace the destination after the archive was fully written.
            File.Move(tempArchive, archiveDestination, overwrite: true);
            _logger.Information("Archive generated successfully at '{destination}'.", archiveDestination);
            return true;
        }
        catch (OperationCanceledException)
        {
            _logger.Information("Archive generation was cancelled.");
            TryDelete(tempArchive);
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to generate archive.");
            TryDelete(tempArchive);
            return false;
        }

        static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // suppress
            }
        }
    }
}
