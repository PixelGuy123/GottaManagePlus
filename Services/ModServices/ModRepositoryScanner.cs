using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ModServices;

/// <summary>
/// A service responsible for scanning BepInEx/Plugins folder and filling it up to the currently active profile.
/// </summary>
public sealed class ModRepositoryScanner(
    ILogger logger,
    GameEnvironmentController controller,
    ManifestLoader manifestLoader)
{
    // ---- Private -----
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _controller = controller;
    private readonly ManifestLoader _manifestLoader = manifestLoader;

    // ---- Public -----
    /// <summary>
    /// Scans <c>BepInEx/Plugins</c> folder and adds all readable mods from the folder.
    /// </summary>
    /// <param name="profileMetadata">The <see cref="ProfileMetadata"/> instance to be updated. <see langword="null"/> can be used if the intention is a scan-only procedure.</param>
    /// <param name="progress">The progress of the scan.</param>
    /// <param name="ct">The cancellation token in case this operation needs to be canceled.</param>
    public async Task ScanRepository(ProfileMetadata? profileMetadata, IProgress<ProgressReport>? progress, CancellationToken ct = default)
    {
        _logger.Information("Scanning mod repository on '{profile}'.", profileMetadata);
        // Get BepInEx/Plugins.
        var pluginsPath =
            _controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PluginsFolder);

        // If directory does not exist (e.g. stock game without BepInEx), keep existing profile
        // mod data untouched instead of wiping it.
        if (!Directory.Exists(pluginsPath))
        {
            _logger.Warning("Plugins folder is missing, skipping mod repository scan...");
            return;
        }

        // Store a backup in case of failure/cancellation.
        var modDataFilesBackup = new List<ModManifest>(profileMetadata?.ModDataFiles ?? []);

        try
        {
            // Clean up the profile's mods.
            profileMetadata?.ModDataFiles.Clear();

            // Go through each folder in the path.
            foreach (var directory in Directory.EnumerateDirectories(pluginsPath))
            {
                ct.ThrowIfCancellationRequested();

                // Attempt to load the mod's manifest if there's one.
                var manifest = await _manifestLoader.LoadMetadataAsync(directory, progress, ct);
                ct.ThrowIfCancellationRequested();

                // If the manifest exists, add it to the profile again.
                if (manifest != null)
                {
                    // Determine the real activation state from the files on disk if metadata
                    // was not present or the dll/disabled state disagrees.
                    SyncActivationState(manifest);

                    // Persist metadata for mods that were placed manually (no .metadata yet).
                    if (string.IsNullOrEmpty(manifest.Metadata.Path) || !File.Exists(manifest.Metadata.Path))
                    {
                        try
                        {
                            manifest.SaveMetadataToDisk(_controller, _logger);
                            manifest.Metadata.Thumbnail ??= manifest.Metadata.DetermineImageThroughCheck();
                        }
                        catch (Exception ex)
                        {
                            _logger.Warning(ex, "Failed to save missing metadata for '{Name}'.", manifest.Name);
                        }
                    }

                    _logger.Information("Adding '{Name}' to the profile.", manifest.Name);
                    profileMetadata?.ModDataFiles.Add(manifest);
                }
                else _logger.Warning("Failed to add plugin from directory '{dir}'.", directory);
            }
        }
        catch (OperationCanceledException)
        {
            // Revert change here.
            if (profileMetadata != null) profileMetadata.ModDataFiles = modDataFilesBackup;
            _logger.Warning("Mod scan cancelled!");
        }
        catch (Exception e)
        {
            if (profileMetadata != null) profileMetadata.ModDataFiles = modDataFilesBackup;
            _logger.Error(e, "Something went wrong during mod scan!");
        }
    }

    private void SyncActivationState(ModManifest manifest)
    {
        // Asset-only mods have no dll to inspect and are considered active.
        var hasAnyFile = false;
        var hasActive = false;

        try
        {
            var pluginDir = manifest.GetPluginDirectoryFromManifest(_controller);
            foreach (var plugin in manifest.Plugins)
            {
                var relative = plugin.ToString().Replace('\\', '/').TrimStart('/');
                var full = Path.Combine(pluginDir, relative.Replace('/', Path.DirectorySeparatorChar));
                var disabled = Path.ChangeExtension(full, Constants.PluginDisabledExtension);
                if (File.Exists(full)) { hasAnyFile = true; hasActive = true; }
                else if (File.Exists(disabled)) { hasAnyFile = true; }
            }

            var patcherDir = _controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PatchersFolder);
            foreach (var patcher in manifest.Patchers)
            {
                var relative = PatcherIndexManager.GetPatcherInstallRelativePath(patcher.ToString());
                var full = Path.Combine(patcherDir, relative.Replace('/', Path.DirectorySeparatorChar));
                var disabled = Path.ChangeExtension(full, Constants.PluginDisabledExtension);
                if (File.Exists(full)) { hasAnyFile = true; hasActive = true; }
                else if (File.Exists(disabled)) { hasAnyFile = true; }
            }
        }
        catch (Exception e)
        {
            _logger.Warning(e, "Failed to inspect activation state for '{Name}'.", manifest.Name);
            return;
        }

        if (hasAnyFile)
            manifest.Metadata.Activated = hasActive;
        else if (manifest.Plugins.Count == 0 && manifest.Patchers.Count == 0)
            manifest.Metadata.Activated = true;
    }
}
