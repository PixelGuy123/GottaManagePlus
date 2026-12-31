using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GottaManagePlus.Interfaces.ModManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;
using ModManifestContext = GottaManagePlus.Utils.SourceGenerators.ModManifestContext;

namespace GottaManagePlus.Services.ModServices;

/// <summary>
/// Builds a manifest for mods that follow standard install layouts without a persisted GMP manifest.
/// </summary>
public sealed class StandardLayoutManifestGenerator(ILogger logger, GameEnvironmentController controller) : IManifestGenerator
{
    private readonly ILogger _logger = logger;
    private readonly GameEnvironmentController _controller = controller;

    public async Task<ModManifest?> GenerateAsync(string modRootPath, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(modRootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(root)) return null;

        var plugins = new List<string>();
        var patchers = new List<string>();
        var assets = new List<DestinedAsset>();

        var gmpFolderName = _controller.CurrentEnvironment != null
            ? Path.GetFileName(_controller.SearchAbsolutePath(Constants.App_RootFolder))
            : Constants.App_SpecialFolderForMods_Name;
        var gmpRoot = Path.GetFullPath(Path.Combine(root, gmpFolderName))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var bepPluginsDir = Path.Combine(root, Constants.BepInExFolderName, Constants.PluginsFolder);
        if (Directory.Exists(bepPluginsDir))
        {
            foreach (var dll in Directory.EnumerateFiles(bepPluginsDir, "*.dll", SearchOption.AllDirectories))
            {
                if (IsUnderDirectory(dll, gmpRoot)) continue;
                plugins.Add(Path.GetRelativePath(root, dll));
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

        if (plugins.Count == 0)
        {
            foreach (var dll in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly))
                plugins.Add(Path.GetFileName(dll));
        }

        const string moddedDestination = "BALDI_Data/StreamingAssets/Modded";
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

        if (assets.Count == 0)
        {
            var topDirs = Directory.EnumerateDirectories(root)
                .Where(d => !IsSpecialTopLevelFolder(Path.GetFileName(d)))
                .Where(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Any())
                .ToList();
            foreach (var dir in topDirs)
            {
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

        try
        {
            var manifestDirectory = Path.Combine(root, Constants.App_SpecialFolderForMods_Name);
            Directory.CreateDirectory(manifestDirectory);
            var manifestPath = Path.Combine(manifestDirectory, Constants.ModManifestDefaultFileName);
            var json = JsonSerializer.Serialize(manifest, ModManifestContext.Default.ModManifest);
            await File.WriteAllTextAsync(manifestPath, json, cancellationToken);
            _logger.Information("Generated automatic manifest for '{Name}' ({Guid}).", manifest.Name, manifest.Guid);
            return manifest;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to persist automatically generated manifest.");
            return null;
        }
    }

    private static bool IsUnderDirectory(string filePath, string directoryPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var directoryWithSeparator = directoryPath + Path.DirectorySeparatorChar;
        return Path.GetFullPath(filePath).StartsWith(directoryWithSeparator, comparison);
    }

    private static bool IsSpecialTopLevelFolder(string folderName) =>
        folderName.Equals(Constants.App_SpecialFolderForMods_Name, StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals(Constants.BepInExFolderName, StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("BALDI_Data", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("MonoBleedingEdge", StringComparison.OrdinalIgnoreCase);
}
