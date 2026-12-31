using System.Text.Json;
using GottaManagePlus.Interfaces.ModManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;
using ModManifestContext = GottaManagePlus.Utils.SourceGenerators.ModManifestContext;

namespace GottaManagePlus.Services.ModServices;

/// <summary>
/// A class in charge of loading a <see cref="ModManifest"/> instance from a given path.
/// </summary>
public sealed class ManifestLoader(
    ILogger logger,
    GameEnvironmentController controller,
    IManifestGenerator manifestGenerator)
{
    // ---- Private -----
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _controller = controller;
    private readonly IManifestGenerator _manifestGenerator = manifestGenerator;

    // ---- Public ----
    /// <summary>
    /// Loads a metadata file based on the path: <c>archiveRoot/.gmp/manifest.json</c>.
    /// If no manifest exists, a manifest is generated automatically for standard
    /// BepInEx / Baldi's Basics Plus content layouts.
    /// </summary>
    /// <param name="modRootPath">The root folder of the (extracted) mod.</param>
    /// <param name="progress">The progress to be reported back.</param>
    /// <param name="cancellationToken">The token, in case the process is canceled.</param>
    /// <returns>Returns a <see cref="ModManifest"/> with the manifest generated.</returns>
    public async Task<ModManifest?> LoadMetadataAsync(string modRootPath, IProgress<ProgressReport>? progress, CancellationToken cancellationToken = default)
    {
        // Locate .gmp/manifest.json
        var manifestPath = Path.Combine(modRootPath, Constants.App_SpecialFolderForMods_Name, Constants.ModManifestDefaultFileName);
        if (!File.Exists(manifestPath))
        {
            _logger.Information("No GMP manifest found at '{path}', attempting automatic manifest detection...", manifestPath);
            var autoManifest = await _manifestGenerator.GenerateAsync(modRootPath, cancellationToken);
            if (autoManifest == null)
            {
                _logger.Warning("Missing manifest and no recognized mod layout: '{path}'", manifestPath);
                return null;
            }
        }

        // Extract JSON data into an object
        try
        {
            // Load the manifest in memory
            progress?.Report(new ProgressReport("Reading manifest file..."));
            _logger.Information("Reading manifest ('{ManifestPath}')...", manifestPath);
            var json = await File.ReadAllTextAsync(manifestPath, cancellationToken);
            var manifest = JsonSerializer.Deserialize(json, ModManifestContext.Default.ModManifest);
            if (manifest == null)
            {
                _logger.Warning("Failed to deserialize metadata (null result).");
                return null;
            }
            var metadataLoaded = await manifest.LoadMetadataFromDiskAsync(_controller, _logger, cancellationToken);
            if (!metadataLoaded)
            {
                manifest.Metadata = new ModMetadata
                {
                    Activated = true,
                    LastUpdateDate = DateOnly.FromDateTime(DateTime.Now)
                };
            }

            // Look for supported versions file
            var dir = Path.GetDirectoryName(manifestPath);

            if (dir == null) return manifest;

            var versionFile = Directory
                .EnumerateFiles(dir, $"{Constants.ModSupportForGameVersionPreviewFilePrefixName}*").FirstOrDefault();
            if (versionFile == null)
            {
                manifest.SupportsCurrentVersion = true;
                return manifest;
            }

            var fileName = Path.GetFileName(versionFile);
            var versionsPart = fileName[Constants.ModSupportForGameVersionPreviewFilePrefixName.Length..];
            if (!string.IsNullOrEmpty(versionsPart))
            {
                // Use '_' to split each version found
                manifest.Metadata.SupportedPlusVersions = versionsPart.Split('_', StringSplitOptions.RemoveEmptyEntries)
                    .ToList().ConvertAll(str => new WrappedGameVersion(str));
                
                // Update manifest status over Plus version
                var gameVersion = _controller.CurrentEnvironment?.GameVersion ?? new WrappedGameVersion("0.0.0");
                manifest.SupportsCurrentVersion =
                    manifest.Metadata.SupportedPlusVersions.Contains(gameVersion);
            }
            else
            {
                manifest.SupportsCurrentVersion = true;
            }

            return manifest;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error loading manifest.");
            return null;
        }
    }
}
