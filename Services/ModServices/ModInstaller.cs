using GottaManagePlus.Models;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Models.System;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Services.ProfileServices;
using Serilog;

namespace GottaManagePlus.Services.ModServices;

/// <summary>
/// Coordinates the complete end-to-end process of installing a mod from a compressed archive file
/// into the target game folder.
/// </summary>
public sealed class ModInstaller(
    ILogger logger,
    ModArchiveExtractor modArchiveExtractor,
    ManifestLoader manifestLoader,
    SecurityScanner securityScanner,
    ResourceInstaller resourceInstaller,
    ProfileManager profileManager,
    GameEnvironmentController controller,
    SettingsService settingsService)
{
    // ---- Private ----
    private readonly ILogger _logger = logger;
    private readonly ModArchiveExtractor _modArchiveExtractor = modArchiveExtractor;
    private readonly ManifestLoader _manifestLoader = manifestLoader;
    private readonly SecurityScanner _securityScanner = securityScanner;
    private readonly ResourceInstaller _resourceInstaller = resourceInstaller;
    private readonly ProfileManager _profileManager = profileManager;
    private readonly GameEnvironmentController _controller = controller;
    private readonly SettingsService _settingsService = settingsService;

    // ---- Public ----
    /// <summary>
    /// Installs a mod into the respective environment's mod folder.
    /// </summary>
    /// <param name="archivePath">The path to be extracted.</param>
    /// <param name="progress">The progress report.</param>
    /// <param name="cancellationToken">The token to cancel this entire operation.</param>
    /// <returns>Returns an instance of <see cref="ModInstallationResult"/> with the report of the installation.</returns>
    public async Task<ModInstallationResult> InstallModArchiveAsync(
        string archivePath,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Log initiation
        _logger.Information("Initiating installation of {modName}...",
            Path.GetFileNameWithoutExtension(archivePath));

        var results = new ModInstallationResult();
        TemporaryDirectoryInfo? temporaryDirectory = null;
        try
        {
            // 0. Installation requires an active game environment and profile.
            if (_controller.CurrentEnvironment == null)
            {
                results.FailureReason = "No valid game environment is set.";
                _logger.Warning("Cannot install mod: no game environment.");
                return results;
            }

            var currentProfile = _profileManager.ActiveProfile;
            if (currentProfile == null)
            {
                results.FailureReason = "No active profile is selected.";
                _logger.Warning("Cannot install mod: no active profile.");
                return results;
            }

            if (!File.Exists(archivePath))
            {
                results.FailureReason = "The mod archive does not exist.";
                _logger.Warning("Mod archive does not exist: '{Path}'", archivePath);
                return results;
            }

            // 2. First, we need to physically extract the archive to somewhere, so that
            // file manipulation can be performed.
            progress?.Report(new ProgressReport("Installing Mod", "Extracting archive..."));
            temporaryDirectory = await _modArchiveExtractor.ExtractToTempAsync(archivePath, _controller, cancellationToken);
            if (temporaryDirectory == null)
            {
                results.FailureReason = "Failed to extract the mod archive (invalid or corrupted archive, or unsafe paths).";
                _logger.Warning("Failed to extract mod archive.");
                return results;
            }

            var tempDirPath = temporaryDirectory.DirectoryInfo.FullName;
            cancellationToken.ThrowIfCancellationRequested();

            // 3. Then, we ought to generate a manifest representation of the mod to understand its structure.
            progress?.Report(new ProgressReport("Installing Mod", "Analyzing mod..."));
            var manifest =
                await _manifestLoader.LoadMetadataAsync(tempDirPath, progress, cancellationToken);

            if (manifest == null)
            {
                results.FailureReason = "The archive does not contain a valid GMP mod manifest or a recognized BepInEx/content mod layout.";
                _logger.Warning("Manifest is null!");
                return results;
            }

            // Reject duplicates (same GUID or same generated plugin name hash).
            var duplicate = currentProfile.ModDataFiles.FirstOrDefault(m =>
                string.Equals(m.Guid, manifest.Guid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.ToString(), manifest.ToString(), StringComparison.OrdinalIgnoreCase));
            if (duplicate != null)
            {
                results.FailureReason = $"A mod with the same identity is already installed ('{duplicate.Name}').";
                _logger.Warning("Duplicate mod installation rejected: {Name}", manifest.Name);
                return results;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 4. After the manifest is scanned, we can start by checking the plugins and assets:
            // do they contain any suspicious files?
            progress?.Report(new ProgressReport("Installing Mod", "Scanning for security issues..."));
            var isSafeToLoad = await _securityScanner.ScanAsync(tempDirPath, _controller, results, progress, manifest, cancellationToken);

            // If the manifest is unsafe, check settings to see if we should forcefully cancel
            if (!isSafeToLoad)
            {
                // Check if the user has enabled the setting to forcefully cancel on security issues
                if (_settingsService.CurrentSettings.CancelOnSecurityIssues)
                {
                    _logger.Warning("The manifest is unsafe and CancelOnSecurityIssues is enabled! Canceling installation...");
                    results.Cancelled = true;
                    results.FailureReason = "Installation cancelled because the mod triggered security warnings.";
                    return results;
                }

                // Otherwise, log the warning but continue
                _logger.Warning("The manifest has security issues, but installation will continue.");
            }

            // 5. After scanning, after getting manifest, we have everything ready;
            // now, move the files (exposed by the manifest) to the right places.
            progress?.Report(new ProgressReport("Installing Mod", "Installing files..."));
            var resourceInstallationResult = _resourceInstaller.InstallResources(tempDirPath, manifest);

            if (resourceInstallationResult.IsFailure)
            {
                results.FailureReason = $"Failed to install mod files: {resourceInstallationResult.Error}";
                _logger.Warning("Failed to install all resources from archive: {Error}", resourceInstallationResult.Error);
                return results;
            }

            // 6. Register the mod to the active profile.
            currentProfile.ModDataFiles.Add(manifest);

            results.Metadata = manifest;
            results.Success = true;

            // Persist the profile so the newly installed mod survives restarts/restores.
            try
            {
                await _profileManager.SaveActiveProfile(progress);
            }
            catch (Exception saveEx)
            {
                _logger.Warning(saveEx, "Mod installed, but failed to save active profile after installation.");
            }

            _logger.Information("Installation done with success!");
        }
        catch (OperationCanceledException)
        {
            results.Cancelled = true;
            results.FailureReason = "Installation was cancelled.";
            _logger.Warning("Mod installation canceled!");
        }
        catch (Exception e)
        {
            results.FailureReason = e.Message;
            _logger.Error(e, "Unknown error broke the installation!");
        }
        finally // On the end, always delete the temporary directory
        {
            try
            {
                temporaryDirectory?.Dispose();
            }
            catch
            {
                // suppression
            }
        }

        return results;
    }
}
