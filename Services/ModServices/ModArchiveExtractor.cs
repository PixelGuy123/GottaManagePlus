using GottaManagePlus.Models;
using GottaManagePlus.Models.System;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;
using SharpCompress.Archives;

namespace GottaManagePlus.Services.ModServices;

/// <summary>
/// A service for extracting mod archives.
/// </summary>
public sealed class ModArchiveExtractor(ILogger logger)
{
    // ---- Private -----
    private readonly ILogger _logger = logger;
    
    // ---- Public ----
    /// <summary>
    /// Extracts an archive to a uniquely named temporary directory.
    /// </summary>
    /// <param name="archivePath">Path to the archive file.</param>
    /// <param name="controller">The controller for folder access.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <returns>Path to the temporary directory containing extracted files.</returns>
    /// <exception cref="ArchiveExtractionException">Thrown when extraction fails.</exception>
    public async Task<TemporaryDirectoryInfo?> ExtractToTempAsync(string archivePath, GameEnvironmentController controller, CancellationToken cancellationToken = default)
    {
        // 1. Get a temporary directory to actually extract the archive.
        _logger.Information("Extractor - Creating sub directory...");
        var temporaryDirectory = controller.CreateTempSubdirectory(_logger);
        try
        {
            var tempRoot = temporaryDirectory.DirectoryInfo.FullName;
            _logger.Information("Extractor - Subdirectory created at '{TemporaryDirectoryFullName}'.",
                tempRoot);

            if (!File.Exists(archivePath))
            {
                _logger.Warning("Extractor - Archive does not exist: '{ArchivePath}'", archivePath);
                temporaryDirectory.Dispose();
                return null;
            }

            // 2. Extract everything to that temporary directory.
            _logger.Information("Extractor - Extracting archive to directory...");
            using var archiveExtractor = ArchiveFactory.OpenArchive(archivePath);
            var entries = archiveExtractor.Entries.ToList();

            // Validate every entry before writing anything (prevents zip-slip).
            foreach (var entry in entries)
            {
                if (string.IsNullOrEmpty(entry.Key)) continue;
                _ = ArchiveSafetyUtils.GetSafeEntryPath(tempRoot, entry.Key);
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // If null, skip
                if (string.IsNullOrEmpty(entry.Key))
                {
                    _logger.Warning("Extractor - Skipped an invalid entry...");
                    continue;
                }

                _logger.Information("Extractor - Extracting '{EntryKey}' to directory...", entry.Key);

                // Writes the asset into the storage
                await entry.WriteToDirectoryAsync(tempRoot, new SharpCompress.Common.ExtractionOptions
                {
                    ExtractFullPath = true,
                    Overwrite = true
                }, cancellationToken);
            }
            
            // 3. If a ".gmp" folder exists somewhere in the tree, the folder containing it
            // is the real mod root. Move its content up to the temporary root.
            string? gmpParent = null;
            Queue<string> directories = [];
            directories.Enqueue(tempRoot);
            while (gmpParent == null && directories.Count != 0)
            {
                var dequeuedDir = directories.Dequeue();
                foreach (var dir in Directory.EnumerateDirectories(dequeuedDir))
                {
                    if (Path.GetFileName(dir).Equals(Constants.App_SpecialFolderForMods_Name, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.Information("Extractor - Localized GMP in parent folder '{parent}'.", dequeuedDir);
                        gmpParent = dequeuedDir;
                        break;
                    }
                    directories.Enqueue(dir);
                }
            }

            if (gmpParent != null && !PathsEqual(gmpParent, tempRoot))
            {
                _logger.Information("Extractor - Moving GMP root '{gmpRoot}' content to temporary root.", gmpParent);
                new DirectoryInfo(gmpParent).MoveInnerContentTo(tempRoot, _logger);
            }

            DeleteEmptyDirectories(tempRoot);

            // 3.5. Many GameBanana archives ship the actual mod inside a top-level "Mod"
            // folder alongside a README/TemplatePack. When that folder contains a known
            // layout, treat it as the mod root even if other top-level entries exist.
            if (gmpParent == null)
            {
                var explicitModDir = Directory.EnumerateDirectories(tempRoot)
                    .FirstOrDefault(d => IsNamedModWrapper(d) && ContainsLayoutMarker(d, 0));
                if (explicitModDir != null)
                {
                    _logger.Information("Extractor - Moving explicit mod wrapper '{Wrapper}' content to temporary root.", explicitModDir);
                    new DirectoryInfo(explicitModDir).MoveInnerContentTo(tempRoot, _logger);
                    DeleteEmptyDirectories(tempRoot);
                }
            }

            // 4. Standard (non-GMP) archives often wrap their content in one or more
            // extra folders (e.g. "Mod/", "CoreTexturesForTexturePackMod/"). Unwrap those.
            for (var depth = 0; depth < 5; depth++)
            {
                var topDirs = Directory.GetDirectories(tempRoot);
                var topFiles = Directory.GetFiles(tempRoot);
                if (topDirs.Length != 1 || topFiles.Length != 0) break;

                var soleDir = topDirs[0];
                if (!ShouldUnwrapWrapper(soleDir)) break;

                _logger.Information("Extractor - Unwrapping wrapper folder '{Wrapper}'.", Path.GetFileName(soleDir));
                new DirectoryInfo(soleDir).MoveInnerContentTo(tempRoot, _logger);
                DeleteEmptyDirectories(tempRoot);
            }

            _logger.Information("Extractor - Successfully extracted the assets!");
            return temporaryDirectory;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Extractor - An error occurred during the extraction.");
            temporaryDirectory.Dispose();
            return null;
        }
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Removes all empty directories inside <paramref name="rootPath"/> (bottom-up), keeping the root itself.
    /// </summary>
    private static void DeleteEmptyDirectories(string rootPath)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(rootPath, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    /// <summary>
    /// Determines whether a sole top-level folder is merely a wrapper around a recognized
    /// BepInEx / Baldi's Basics Plus mod layout.
    /// </summary>
    private static bool IsNamedModWrapper(string directoryPath)
    {
        var name = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return name.Equals("Mod", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Mods", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldUnwrapWrapper(string directoryPath)
    {
        var name = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        // Never unwrap actual layout root folders.
        if (name.Equals(Constants.BepInExFolderName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals("BALDI_Data", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(Constants.App_SpecialFolderForMods_Name, StringComparison.OrdinalIgnoreCase))
            return false;

        // A lone "Mod" / "Mods" / "plugins" folder with files in it is a wrapper.
        if (name.Equals("Mod", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Mods", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Plugins", StringComparison.OrdinalIgnoreCase))
            return Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories).Any();

        // Containers named like a release/wrapper folder that hold recognized content.
        if (ContainsLayoutMarker(directoryPath, 0))
            return true;

        // Otherwise only unwrap if the folder name looks like a generic wrapper.
        // (A single top-level texture/content folder should be preserved as the asset name.)
        return false;
    }

    private static bool ContainsLayoutMarker(string directoryPath, int depth)
    {
        if (depth > 4) return false;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(directoryPath))
            {
                var name = Path.GetFileName(dir);
                if (name.Equals(Constants.BepInExFolderName, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("BALDI_Data", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(Constants.App_SpecialFolderForMods_Name, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Mod", StringComparison.OrdinalIgnoreCase))
                    return true;

                if (ContainsLayoutMarker(dir, depth + 1))
                    return true;
            }

            if (Directory.EnumerateFiles(directoryPath, "*.dll", SearchOption.TopDirectoryOnly).Any())
                return true;
        }
        catch
        {
            // Ignore access errors
        }

        return false;
    }
}
