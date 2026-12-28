using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GottaManagePlus.Models;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Services.GameEnvironmentServices;
using Serilog;
using ModManifestContext = GottaManagePlus.Utils.SourceGenerators.ModManifestContext;

namespace GottaManagePlus.Utils;

public static class ModManifestUtils
{
    // Cache for thumbnail images
    private static readonly Dictionary<string, Bitmap> BitmapThumbnailCache = [];
    private static readonly object BitmapCacheLock = new();
    
    // Enum for a planed ModManifest's assets
    public enum AssetType
    {
        Asset,
        Plugin,
        Patcher
    }

    /// <summary>
    /// Returns the raw relative text for an <see cref="Models.System.OsPath"/> (stripping any
    /// Windows long-path prefix that may have been persisted by older versions).
    /// </summary>
    private static string AsRelativeText(Models.System.OsPath path)
    {
        var text = string.IsNullOrEmpty(path.BasePath) ? path.NormalizedPath : path.BasePath;
        if (text.StartsWith(@"\\?\", StringComparison.Ordinal))
            text = text[4..];
        return text;
    }

    /// <summary>
    /// Resolves a relative path against <paramref name="basePath"/> and throws if it would escape it.
    /// </summary>
    private static string ResolveUnderBase(string basePath, string relativePath, string description)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new InvalidDataException($"The {description} path is empty.");

        var normalized = relativePath.Replace('\\', '/');
        if (Path.IsPathRooted(relativePath) || normalized.StartsWith('/') || normalized.Contains(':'))
            throw new InvalidDataException($"The {description} path '{relativePath}' must be relative.");

        var baseFull = Path.GetFullPath(basePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(baseFull,
            normalized.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!candidate.StartsWith(baseFull + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException($"The {description} path '{relativePath}' attempts to escape the mod folder.");

        return candidate;
    }

    private static IEnumerable<string> CandidateThumbnailPaths(string? metadataPath)
    {
        if (string.IsNullOrEmpty(metadataPath)) yield break;
        var metadataDir = Path.GetDirectoryName(metadataPath);
        if (string.IsNullOrEmpty(metadataDir)) yield break;

        // The metadata lives in the mod's ".gmp" folder; some mods place the thumbnail
        // in the ".gmp" folder itself, others in the parent (mod root) folder.
        var parentDir = Path.GetDirectoryName(metadataDir);
        string[] dirs = string.IsNullOrEmpty(parentDir) ? [metadataDir] : [metadataDir, parentDir];
        string[] extensions = [".png", ".bmp", ".jpg", ".jpeg"];

        foreach (var dir in dirs)
        foreach (var ext in extensions)
            yield return Path.Combine(dir, "thumbnail" + ext);
    }

    /// <param name="metadata">The <see cref="ModMetadata"/> to be used.</param>
    extension(ModMetadata metadata)
    {
        /// <summary>
        /// Attempts to load the thumbnail URI of a <see cref="ModMetadata"/> and caches it into a global <see cref="Dictionary{string,Bitmap}"/>. 
        /// </summary>
        /// <returns>Returns an instance of <see cref="Bitmap"/> if successful, or return <see langword="null"/> if anything goes wrong.</returns>
        public Bitmap? GetThumbnailImageAsBitmap()
        {
            if (string.IsNullOrEmpty(metadata.Thumbnail)) return null;

            var key = metadata.Thumbnail;
            lock (BitmapCacheLock)
            {
                if (BitmapThumbnailCache.TryGetValue(key, out var cached))
                    return cached;
            }

            // Otherwise, just load it and cache it
            try
            {
                Bitmap? image = null;
                if (Path.IsPathRooted(metadata.Thumbnail) || File.Exists(metadata.Thumbnail))
                {
                    // Local files (absolute Windows paths) are not valid "file://" URIs.
                    if (File.Exists(metadata.Thumbnail))
                    {
                        using var stream = File.OpenRead(metadata.Thumbnail);
                        image = new Bitmap(stream);
                    }
                }
                else if (Uri.TryCreate(metadata.Thumbnail, UriKind.Absolute, out var uri))
                {
                    using var stream = AssetLoader.Open(uri);
                    image = new Bitmap(stream);
                }

                if (image == null) return null;

                lock (BitmapCacheLock)
                {
                    if (BitmapThumbnailCache.TryGetValue(key, out var cached))
                    {
                        image.Dispose();
                        return cached;
                    }
                    BitmapThumbnailCache[key] = image;
                }
                return image;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Checks whether the image is a file that is valid (png, bmp and jpg).
        /// </summary>
        /// <returns>A path of the file if it exists; otherwise, null.</returns>
        public string? DetermineImageThroughCheck()
        {
            foreach (var path in CandidateThumbnailPaths(metadata.Path))
                if (File.Exists(path))
                    return path;
            return null;
        }
    }

    /// <param name="manifest">The manifest to be exposed.</param>
    extension(ModManifest manifest)
    {
        /// <summary>
        /// Get the path from a <see cref="ModManifest"/> instance using its own attributes for the Plugins folder.
        /// </summary>
        /// <param name="controller">The controller for controlled search.</param>
        /// <returns>A <see cref="string"/> with the proper path to the Plugins folder.</returns>
        public string GetPluginDirectoryFromManifest(GameEnvironmentController controller) =>
            controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PluginsFolder, manifest.ToString());
        
        /// <summary>
        /// Gets the absolute file system path where the mod's metadata file should be stored.
        /// </summary>
        /// <param name="controller">The controller for controlled search.</param>
        /// <returns>The full path to the .metadata file.</returns>
        public string GetMetadataFilePath(GameEnvironmentController controller) =>
            Path.Combine(
                manifest.GetPluginDirectoryFromManifest(controller),
                Constants.App_SpecialFolderForMods_Name,
                Constants.ModMetadataDefaultFileName);

        /// <summary>
        /// Gather all the assets and plugins registered in the manifest in a single array.
        /// </summary>
        /// <param name="controller">The controller to gather the destination location.</param>
        /// <param name="relativeBasePath">The base path the relative paths from the manifest will address.</param>
        /// <returns>An array filled with paths and whether they
        /// are an asset (<see langword="true"/>) or a plugin (<see langword="false"/>).</returns>
        public (AssetType assetType, DestinedAsset destinedAsset)[] GetAllResources(GameEnvironmentController controller, string relativeBasePath)
        {
            var basePath = Path.GetFullPath(relativeBasePath);

            // Validate every relative path up-front so a malicious manifest cannot make
            // GMP read/install files from outside the extracted mod folder.
            var pluginEntries = new List<(string Relative, string Combined)>();
            foreach (var plugin in manifest.Plugins)
            {
                var relative = AsRelativeText(plugin);
                _ = ResolveUnderBase(basePath, relative, "plugin");
                pluginEntries.Add((relative, relative));
            }

            var patcherEntries = new List<(string Relative, string Combined)>();
            foreach (var patcher in manifest.Patchers)
            {
                var relative = AsRelativeText(patcher);
                _ = ResolveUnderBase(basePath, relative, "patcher");
                patcherEntries.Add((relative, relative));
            }

            var assetEntries = new List<(DestinedAsset Asset, string LocalAbsolute, string? Destination)>();
            foreach (var asset in manifest.Assets)
            {
                var localRelative = AsRelativeText(asset.LocalPath);
                var localAbsolute = ResolveUnderBase(basePath, localRelative, "asset");
                string? destination = null;
                if (!string.IsNullOrEmpty(asset.Destination))
                {
                    var destRelative = AsRelativeText(asset.Destination.Value);
                    if (Path.IsPathRooted(destRelative))
                        throw new InvalidDataException($"The asset destination '{destRelative}' must be relative to the game root.");
                    destination = controller.SearchAbsolutePath(destRelative);
                }

                assetEntries.Add((asset, localAbsolute, destination));
            }

            // Sum up of files to gather (Plugins have the size bigger due to .xml and .pdb files).
            var max = pluginEntries.Count * 3 + patcherEntries.Count + assetEntries.Count;
            var array = new (AssetType, DestinedAsset)[max];
            var index = 0;

            // Plugins retrieval
            foreach (var (plugin, _) in pluginEntries)
            {
                var normalizedPlugin = plugin.Replace('\\', '/');
                var directoryName = Path.GetDirectoryName(normalizedPlugin)?.Replace('\\', '/');

                // .dll
                array[index++] = (AssetType.Plugin, new DestinedAsset
                {
                    LocalPath = ResolveUnderBase(basePath, normalizedPlugin, "plugin"),
                });
                // .xml
                var xmlRelative = GetPathFromPlugin(normalizedPlugin, directoryName, ".xml");
                array[index++] = (AssetType.Plugin, new DestinedAsset
                {
                    LocalPath = ResolveUnderBase(basePath, xmlRelative, "plugin metadata"),
                });
                // .pdb
                var pdbRelative = GetPathFromPlugin(normalizedPlugin, directoryName, ".pdb");
                array[index++] = (AssetType.Plugin, new DestinedAsset
                {
                    LocalPath = ResolveUnderBase(basePath, pdbRelative, "plugin symbols"),
                });
            }

            // Patchers retrieval
            foreach (var (patcher, _) in patcherEntries)
            {
                array[index++] = (AssetType.Patcher, new DestinedAsset
                {
                    LocalPath = ResolveUnderBase(basePath, patcher, "patcher"),
                });
            }

            // Assets retrieval
            foreach (var (asset, localAbsolute, destination) in assetEntries)
            {
                array[index++] = (AssetType.Asset, new DestinedAsset
                {
                    LocalPath = localAbsolute,
                    Destination = destination!
                });
            }

            return array;

            static string GetPathFromPlugin(string plugin, string? directoryName, string newExtension)
            {
                var fileName = Path.GetFileNameWithoutExtension(plugin) + newExtension;
                return !string.IsNullOrEmpty(directoryName)
                    ? $"{directoryName}/{fileName}"
                    : fileName;
            }
        }
        /// <summary>
        /// Saves the <see cref="ModMetadata"/> stored in <see cref="ModManifest"/> to disk.
        /// </summary>
        /// <param name="controller">For accessing the environment safely.</param>
        /// <param name="logger">For logging the metadata saving process.</param>
        public void SaveMetadataToDisk(GameEnvironmentController? controller, ILogger? logger = null)
        {
            logger?.Information("Writing .metadata file to disk...");
    
            // Ensure Path is set
            if (string.IsNullOrEmpty(manifest.Metadata.Path))
            {
                if (controller == null)
                    throw new InvalidOperationException("Cannot save metadata: Path is null and no controller provided.");
                
                manifest.Metadata.Path = manifest.GetMetadataFilePath(controller);
            }
    
            var metadataDirectory = Path.GetDirectoryName(manifest.Metadata.Path);
            if (string.IsNullOrEmpty(metadataDirectory))
            {
                logger?.Error("Failed to get the directory name of the metadata file! Path: '{path}'", 
                    manifest.Metadata.Path);
                return;
            }
            DirectoryUtils.GetOrCreate(metadataDirectory);
            File.WriteAllText(manifest.Metadata.Path!,
                JsonSerializer.Serialize(manifest.Metadata, ModManifestContext.Default.ModMetadata));
    
            logger?.Information("Saved .metadata to '{path}' successfully!", manifest.Metadata.Path);
        }
        /// <summary>
        /// Loads from disk the <see cref="ModMetadata"/> instance stored in disk, based on the <paramref name="manifest"/> data.
        /// </summary>
        /// <param name="controller">For accessing the <see cref="ModManifest"/> path.</param>
        /// <param name="logger">For logging the metadata loading process.</param>
        /// <param name="cancellationToken">For cancelling the metadata procedure.</param>
        /// <returns><see langword="true"/> if the metadata was successfully loaded into the <paramref name="manifest"/>; otherwise, <see langword="false"/>.</returns>
        public async Task<bool> LoadMetadataFromDiskAsync(GameEnvironmentController controller, ILogger? logger = null, CancellationToken cancellationToken = default)
        {
            logger?.Information("Loading .metadata file from disk...");
    
            // Get the right path for the .metadata file.
            var metadataPath = manifest.GetMetadataFilePath(controller);
    
            logger?.Debug("Retrieving from path '{path}'...", metadataPath);
            // Look for .metadata file if it is available
            if (!File.Exists(metadataPath))
            {
                logger?.Information("The metadata file does not exist!");
                return false;
            }
    
            // Load the metadata from disk.
            var newMetadata =
                JsonSerializer.Deserialize<ModMetadata>(
                    await File.ReadAllTextAsync(metadataPath, cancellationToken), ModManifestContext.Default.ModMetadata);
    
            // If valid, continue.
            if (newMetadata == null)
            {
                logger?.Information("Failed to load the metadata! Nullable instance found.");
                return false;
            }
    
            // Set up the metadata for the manifest.
            manifest.Metadata = newMetadata;
            newMetadata.Path = metadataPath;
            newMetadata.Thumbnail = newMetadata.DetermineImageThroughCheck();
            logger?.Information("Successfully loaded the metadata file!");
    
            return true;
        }
        
        /// <summary>
        /// Loads from disk the <see cref="ModMetadata"/> instance stored in disk, based on the <paramref name="manifest"/> data.
        /// </summary>
        /// <param name="controller">For accessing the <see cref="ModManifest"/> path.</param>
        /// <param name="logger">For logging the metadata loading process.</param>
        /// <returns><see langword="true"/> if the metadata was successfully loaded into the <paramref name="manifest"/>; otherwise, <see langword="false"/>.</returns>
        public bool LoadMetadataFromDisk(GameEnvironmentController controller, ILogger? logger = null)
        {
            logger?.Information("Loading .metadata file from disk...");
            
            // Get the right path for the .metadata file.
            var metadataPath = manifest.GetMetadataFilePath(controller);
            
            logger?.Debug("Retrieving from path '{path}'...", metadataPath);
            // Look for .metadata file if it is available
            if (!File.Exists(metadataPath))
            {
                logger?.Information("The metadata file does not exist!");
                return false;
            }
            
            // Load the metadata from disk.
            var newMetadata =
                JsonSerializer.Deserialize<ModMetadata>(
                    File.ReadAllText(metadataPath), ModManifestContext.Default.ModMetadata);
            
            // If valid, continue.
            if (newMetadata == null)
            {
                logger?.Information("Failed to load the metadata! Nullable instance found.");
                return false;
            }
            
            // Set up the metadata for the manifest.
            manifest.Metadata = newMetadata;
            newMetadata.Path = metadataPath;
            newMetadata.Thumbnail = newMetadata.DetermineImageThroughCheck();
            logger?.Information("Successfully loaded the metadata file!");
            
            return true;

        }
    }
}
