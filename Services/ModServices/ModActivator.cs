using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ModServices;

public sealed class ModActivator(ILogger logger, GameEnvironmentController controller)
{
    // ---- Private -----
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _controller = controller;

    // ---- Public ----
    /// <summary>
    /// Activates or deactivates a mod by renaming its associated DLL files (plugins and patchers)
    /// and updating the mod's persistent metadata.
    /// </summary>
    /// <param name="manifest">The mod manifest representing the mod to activate or deactivate.</param>
    /// <param name="activate">
    /// <see langword="true"/> to activate the mod (rename .disabled → .dll);
    /// <see langword="false"/> to deactivate the mod (rename .dll → .disabled).
    /// </param>
    /// <returns><see langword="true"/> if the operation succeeded; otherwise <see langword="false"/>.</returns>
    public bool ToggleActivation(ModManifest manifest, bool activate)
    {
        _logger.Information("{Action} mod '{ModName}' (version {Version})",
            activate ? "Activating" : "Deactivating",
            manifest.Name,
            manifest.Version);

        // Track renames to undo them if anything fails midway.
        var completedRenames = new List<(string Source, string Destination)>();
        try
        {
            // Rename plugin files (preserving relative sub-paths inside the mod folder).
            var pluginDir = manifest.GetPluginDirectoryFromManifest(_controller);
            if (Directory.Exists(pluginDir))
            {
                foreach (var pluginRelativePath in manifest.Plugins)
                {
                    var relative = pluginRelativePath.ToString().Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrWhiteSpace(relative)) continue;
                    var fullPath = Path.Combine(pluginDir, relative.Replace('/', Path.DirectorySeparatorChar));
                    RenameDllFile(fullPath, activate, completedRenames);
                }
            }
            else
            {
                _logger.Warning("Plugin directory '{PluginDir}' does not exist. Skipping plugin rename.", pluginDir);
            }

            // Rename patcher files.
            var patcherDir = _controller.SearchAbsolutePath(Constants.BepInExFolderName,
                Constants.PatchersFolder);
            if (Directory.Exists(patcherDir))
            {
                foreach (var patcherRelativePath in manifest.Patchers)
                {
                    var relative = PatcherIndexManager.GetPatcherInstallRelativePath(patcherRelativePath.ToString());
                    if (string.IsNullOrWhiteSpace(relative)) continue;
                    var fullPath = Path.Combine(patcherDir, relative.Replace('/', Path.DirectorySeparatorChar));
                    RenameDllFile(fullPath, activate, completedRenames);
                }
            }
            else
            {
                _logger.Warning("Patcher directory '{PatcherDir}' does not exist. Skipping patcher rename.", patcherDir);
            }

            // Update in-memory activation flag
            manifest.Metadata.Activated = activate;

            // Saves the metadata now.
            manifest.SaveMetadataToDisk(_controller, _logger);

            _logger.Information("Successfully {Action} mod '{ModName}'", activate ? "activated" : "deactivated", manifest.Name);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to {Action} mod '{ModName}'", activate ? "activate" : "deactivate", manifest.Name);

            // Undo completed renames (best-effort, reverse order).
            for (var i = completedRenames.Count - 1; i >= 0; i--)
            {
                var (source, destination) = completedRenames[i];
                try
                {
                    if (File.Exists(destination))
                        File.Move(destination, source, overwrite: true);
                }
                catch (Exception rollbackEx)
                {
                    _logger.Error(rollbackEx, "Failed to undo rename '{Destination}' → '{Source}'.", destination, source);
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Renames a single DLL file between .dll and .disabled based on the activation request.
    /// </summary>
    /// <param name="fullPath">Full filesystem path to the DLL file.</param>
    /// <param name="activate">
    /// <see langword="true"/> to rename a .disabled file back to .dll;
    /// <see langword="false"/> to rename a .dll file to .disabled.
    /// </param>
    /// <param name="completedRenames">Collects completed (source, destination) renames for rollback.</param>
    private void RenameDllFile(string fullPath, bool activate,
        List<(string Source, string Destination)> completedRenames)
    {
        var disabledPath = Path.ChangeExtension(fullPath, Constants.PluginDisabledExtension);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        if (activate)
        {
            if (File.Exists(fullPath))
            {
                // Already active. Clean up a stale disabled copy if both exist.
                if (File.Exists(disabledPath)) File.Delete(disabledPath);
                return;
            }

            if (File.Exists(disabledPath))
            {
                File.Move(disabledPath, fullPath);
                completedRenames.Add((disabledPath, fullPath));
                _logger.Information("Renamed '{DisabledPath}' → '{DllPath}'", disabledPath, fullPath);
            }
            else
            {
                _logger.Warning("File '{FullPath}' not found in the expected state for activation.", fullPath);
            }
        }
        else
        {
            if (File.Exists(fullPath))
            {
                File.Move(fullPath, disabledPath, overwrite: true);
                completedRenames.Add((fullPath, disabledPath));
                _logger.Information("Renamed '{DllPath}' → '{DisabledPath}'", fullPath, disabledPath);
            }
            else
            {
                _logger.Warning("File '{FullPath}' not found in the expected state for deactivation.", fullPath);
            }
        }
    }
}
