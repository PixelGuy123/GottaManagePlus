using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;
using ModManifestContext = GottaManagePlus.Utils.SourceGenerators.ModManifestContext;

namespace GottaManagePlus.Services.ModServices;

/// <summary>
/// A class in charge of generating a <see cref="ModManifest"/> instance from a given path.
/// </summary>
public sealed class ManifestLoader(ILogger logger, GameEnvironmentController controller)
{
    // ---- Private -----
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _controller = controller;

    // ---- Public ----+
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
            var autoManifest = GenerateManifestFromStandardLayout(modRootPath);
            if (autoManifest == null)
            {
                _logger.Warning("Missing manifest and no recognized mod layout: '{path}'", manifestPath);
                return null;
            }

            // Persist the generated manifest so the installation/scanner can pick it up later.
            try
            {
                var manifestDirectory = Path.Combine(modRootPath, Constants.App_SpecialFolderForMods_Name);
                Directory.CreateDirectory(manifestDirectory);
                var json = JsonSerializer.Serialize(autoManifest, ModManifestContext.Default.ModManifest);
                await File.WriteAllTextAsync(manifestPath, json, cancellationToken);
                _logger.Information("Generated automatic manifest for '{Name}' ({Guid}).", autoManifest.Name, autoManifest.Guid);
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to persist automatically generated manifest.");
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
            // Load the metadata from disk. If none exists yet, start from a default active state;
            // the installer (or repository scanner) will persist it afterwards.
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
                // No restriction file: assume the mod supports the current version.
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

    /// <summary>
    /// Builds a <see cref="ModManifest"/> for mods that follow standard install layouts
    /// (BepInEx plugins/patchers, loose root plugins, or Modded content folders).
    /// </summary>
    private ModManifest? GenerateManifestFromStandardLayout(string modRootPath)
    {
        var root = Path.GetFullPath(modRootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(root)) return null;

        var plugins = new List<string>();
        var patchers = new List<string>();
        var assets = new List<DestinedAsset>();

        // 1. BepInEx-style layout: BepInEx/plugins/*.dll and BepInEx/patchers/*.dll
        var bepPluginsDir = Path.Combine(root, Constants.BepInExFolderName, Constants.PluginsFolder);
        if (Directory.Exists(bepPluginsDir))
        {
            foreach (var dll in Directory.EnumerateFiles(bepPluginsDir, "*.dll", SearchOption.AllDirectories))
            {
                // Manifest paths are always relative to the mod root so the installer and the
                // activation/uninstallation logic agree on where the file lives.
                var relative = Path.GetRelativePath(root, dll);
                if (IsUnderGmpFolder(relative)) continue;
                plugins.Add(relative);
            }
        }

        var bepPatchersDir = Path.Combine(root, Constants.BepInExFolderName, Constants.PatchersFolder);
        if (Directory.Exists(bepPatchersDir))
        {
            foreach (var dll in Directory.EnumerateFiles(bepPatchersDir, "*.dll", SearchOption.AllDirectories))
            {
                patchers.Add(Path.GetRelativePath(root, dll));
            }
        }

        // 2. Loose plugins at the root of the mod folder.
        if (plugins.Count == 0)
        {
            foreach (var dll in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly))
                plugins.Add(Path.GetFileName(dll));
        }

        // 3. Baldi's Basics Plus content mods: BALDI_Data/StreamingAssets/Modded/<name>
        var moddedDestination = "BALDI_Data/StreamingAssets/Modded";
        var moddedDir = Path.Combine(root, "BALDI_Data", "StreamingAssets", "Modded");
        if (Directory.Exists(moddedDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(moddedDir))
            {
                assets.Add(new DestinedAsset
                {
                    LocalPath = Path.GetRelativePath(root, dir),
                    Destination = moddedDestination
                });
            }
        }

        // 4. Content mod packaged as one or more top-level asset folders.
        if (assets.Count == 0)
        {
            var topDirs = Directory.EnumerateDirectories(root)
                .Where(d => !IsSpecialTopLevelFolder(Path.GetFileName(d)))
                .Where(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Any())
                .ToList();
            foreach (var dir in topDirs)
            {
                // When loose dlls exist at the root, additional folders usually hold
                // configuration/assets that belong alongside the plugin. Treating arbitrary
                // folders as game assets could be destructive, so only do this when there
                // are no plugins/patchers at all.
                if (plugins.Count > 0 || patchers.Count > 0) break;
                assets.Add(new DestinedAsset
                {
                    LocalPath = Path.GetRelativePath(root, dir),
                    Destination = moddedDestination
                });
            }
        }

        if (plugins.Count == 0 && patchers.Count == 0 && assets.Count == 0)
            return null;

        // Derive a readable, stable name. Never use the extraction folder name (which is a
        // random temporary GUID) so the mod identity stays stable across reinstalls.
        string name;
        if (plugins.Count > 0)
            name = Path.GetFileNameWithoutExtension(plugins[0]);
        else if (patchers.Count > 0)
            name = Path.GetFileNameWithoutExtension(patchers[0]);
        else if (assets.Count > 0)
            name = Path.GetFileName(assets[0].LocalPath.BasePath.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        else
            name = Path.GetFileName(root);
        if (string.IsNullOrWhiteSpace(name)) name = "Mod";

        // Stable GUID based on layout so re-scanning the same mod produces the same directory.
        var hashInput = new StringBuilder(name);
        foreach (var p in plugins.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            hashInput.Append("|p:").Append(p.Replace('\\', '/'));
        foreach (var p in patchers.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            hashInput.Append("|t:").Append(p.Replace('\\', '/'));
        foreach (var a in assets.OrderBy(a => a.LocalPath.BasePath, StringComparer.OrdinalIgnoreCase))
            hashInput.Append("|a:").Append(a.LocalPath.BasePath.Replace('\\', '/'));

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput.ToString())))[..12].ToLowerInvariant();

        var manifest = new ModManifest
        {
            Guid = $"plus.auto.{hash}",
            Name = name,
            Version = "0.0.0",
            Author = "Unknown",
            Description = "Automatically detected mod (no GMP manifest was provided).",
            Plugins = [.. plugins.Select(p => (Models.System.OsPath)p.Replace('\\', '/'))],
            Patchers = [.. patchers.Select(p => (Models.System.OsPath)p.Replace('\\', '/'))],
            Assets = assets,
            SupportsCurrentVersion = true
        };
        manifest.Metadata.Activated = true;
        manifest.Metadata.LastUpdateDate = DateOnly.FromDateTime(DateTime.Now);

        return manifest;

        static bool IsUnderGmpFolder(string relativePath) =>
            relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment.Equals(Constants.App_SpecialFolderForMods_Name, StringComparison.OrdinalIgnoreCase));

        static bool IsSpecialTopLevelFolder(string folderName) =>
            folderName.Equals(Constants.App_SpecialFolderForMods_Name, StringComparison.OrdinalIgnoreCase) ||
            folderName.Equals(Constants.BepInExFolderName, StringComparison.OrdinalIgnoreCase) ||
            folderName.Equals("BALDI_Data", StringComparison.OrdinalIgnoreCase) ||
            folderName.Equals("MonoBleedingEdge", StringComparison.OrdinalIgnoreCase);
    }
}
