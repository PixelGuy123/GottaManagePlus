using System.Text.Json;

namespace GottaManagePlus.Models.UI;

/// <summary>
/// An abstract representation of the file tree.
/// </summary>
public class IndexedFile
{
    // The full collection of file paths contained in the archive.
    private readonly List<(string FullPath, string FileName)> _collectedPaths = [];
    public const char CharSeparator = '/';
    
    // Cache for IndexedFiles
    private static readonly Dictionary<int, IndexedFile> IdIndexFileCache = [];
    private static readonly object CacheLock = new();
    
    private IndexedFile(JsonDocument document)
    {
        const string fileTreeArchive = "_aArchiveFileTree";
        var root = document.RootElement;
        
        // Try to check if the document has the expected property.
        if (!root.TryGetProperty(fileTreeArchive, out var archive))
            throw new ArgumentException($"JSON Document does not contain {fileTreeArchive} property.", nameof(document));
        
        // Current path recorded.
        SearchFurther(archive, string.Empty);
        
        return;
        
        void SearchFurther(JsonElement element, string currentPath)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    // Leaf node: add the file
                    var fileName = element.GetString();
                    if (string.IsNullOrWhiteSpace(fileName)) break;
                    var fullPath = string.IsNullOrEmpty(currentPath) ? fileName : currentPath + CharSeparator + fileName;
                    _collectedPaths.Add((fullPath, fileName));
                    break;

                case JsonValueKind.Object:
                    // Recurse into each property
                    foreach (var property in element.EnumerateObject())
                    {
                        // Numeric keys represent unnamed / indexed entries (e.g. "0": "README.txt").
                        var newPath =
                            int.TryParse(property.Name, out _)
                                ? currentPath
                                : string.IsNullOrEmpty(currentPath)
                                    ? property.Name
                                    : currentPath + CharSeparator + property.Name;
                        SearchFurther(property.Value, newPath);
                    }
                    break;

                case JsonValueKind.Array:
                    // Recurse into each array element (no path change)
                    foreach (var item in element.EnumerateArray())
                        SearchFurther(item, currentPath);
                    break;

                case JsonValueKind.Undefined:
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Null:
                default:
                    // Ignore other types (numbers, booleans, null, etc.)
                    break;
            }
        }
    }
    
    // ---- Public ----
    /// <summary>
    /// All file paths collected from the archive file tree.
    /// </summary>
    public IReadOnlyList<(string FullPath, string FileName)> AllPaths => _collectedPaths;

    /// <summary>
    /// Whether the archive contains a recognized GMP or standard GottaManagePlus/BepInEx mod layout.
    /// </summary>
    public bool HasGmpRoot => _collectedPaths.Any(p => IsRecognizedModPath(p.FullPath));

    private static bool IsRecognizedModPath(string fullPath)
    {
        var normalized = fullPath.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(normalized)) return false;

        var segments = normalized.Split(CharSeparator, StringSplitOptions.RemoveEmptyEntries);

        // Any GMP manifest/content folder anywhere in the archive.
        if (segments.Any(s => s.Equals(Constants.App_SpecialFolderForMods_Name, StringComparison.OrdinalIgnoreCase)))
            return true;

        // Standard BepInEx plugin / patcher layouts (possibly wrapped in a top-level folder).
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!segments[i].Equals(Constants.BepInExFolderName, StringComparison.OrdinalIgnoreCase)) continue;
            var isPlugin = segments[i + 1].Equals(Constants.PluginsFolder, StringComparison.OrdinalIgnoreCase);
            var isPatcher = segments[i + 1].Equals(Constants.PatchersFolder, StringComparison.OrdinalIgnoreCase);
            if (!isPlugin && !isPatcher) continue;
            if (segments.Length > i + 2 && normalized.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Baldi's Basics Plus content mods.
        if (normalized.Contains("BALDI_Data/StreamingAssets/Modded/", StringComparison.OrdinalIgnoreCase))
            return true;

        // Loose plugin DLL at the archive root.
        if (normalized.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains(CharSeparator))
            return true;

        return false;
    }
    
    /// <summary>
    /// Finds a file name by the path given.
    /// </summary>
    /// <param name="paths">
    /// The path (or prefix) to be formed. When only a single segment is given, it is matched
    /// as a file name prefix anywhere in the archive.
    /// </param>
    /// <returns>The file name if found; otherwise <see langword="null"/>.</returns>
    public string? FindFileByName(params string[] paths)
    {
        if (paths.Length == 0) return null;

        var fileName = paths[^1];
        var directory = paths.Length > 1
            ? string.Join(CharSeparator, paths[..^1]).Replace('\\', '/').Trim('/')
            : null;

        foreach (var (fullPath, collectedFileName) in _collectedPaths)
        {
            if (!collectedFileName.StartsWith(fileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrEmpty(directory)) return collectedFileName;

            var full = fullPath.Replace('\\', '/');
            var lastSlash = full.LastIndexOf(CharSeparator);
            var actualDirectory = lastSlash > 0 ? full[..lastSlash] : string.Empty;
            if (actualDirectory.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
                actualDirectory.EndsWith(CharSeparator + directory, StringComparison.OrdinalIgnoreCase))
                return collectedFileName;
        }

        return null;
    }

    // ---- Public Constructor ----
    /// <summary>
    /// A static constructor to get a new instance of <see cref="IndexedFile"/> or a cached one.
    /// </summary>
    /// <param name="document">The document root to look for.</param>
    /// <returns>An instance of <see cref="IndexedFile"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the document lacks an identifiable property.</exception>
    public static IndexedFile CreateOrGetIndexedFile(JsonDocument document)
    {
        const string fileId = "_idRow";
        var root = document.RootElement;
        if (!root.TryGetProperty(fileId, out var id))
            throw new ArgumentOutOfRangeException(nameof(document),
                "Document does not contain an identifiable number.");

        var idValue = id.GetInt32();

        // Try to get from cache the indexed file.
        lock (CacheLock)
        {
            if (IdIndexFileCache.TryGetValue(idValue, out var indexedFile)) return indexedFile;

            // Create a new instance from the document.
            indexedFile = new IndexedFile(document);

            // Cache it with the ID.
            IdIndexFileCache[idValue] = indexedFile;

            return indexedFile;
        }
    }
}
