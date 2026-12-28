using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;
using SharpCompress.Common;
using SharpCompress.Writers;

using ProgressReport = GottaManagePlus.Models.ProgressReport; // Avoid ambiguity

namespace GottaManagePlus.Services.ProfileServices.Writers;

/// <summary>
/// A base writer that is responsible for writing <see cref="ProfileMetadata"/> to the local storage.
/// </summary>
public sealed class ProfileZipWriter(ILogger logger)
{
    // Const Fields
    private const ArchiveType CompressedExtension = ArchiveType.Zip;
    
    // ----- Private -----
    private readonly ILogger _logger = logger;
    
    // ----- Public -----
    /// <summary>
    /// Writes a <see cref="ProfileMetadata"/> into a compressed file type.
    /// </summary>
    /// <param name="path">The path this profile will be written at (MUST be a directory).</param>
    /// <param name="profile">The profile itself to be written.</param>
    /// <param name="controller">The environment controller for preventing malicious paths from force-copying things outside the game folder.</param>
    /// <param name="progress">The progress to be reported</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <exception cref="ArgumentException">If the path given is not a directory, this error is raised.</exception>
    public async Task WriteProfileToAsync(string path, ProfileMetadata profile, GameEnvironmentController controller, IProgress<ProgressReport>? progress, CancellationToken cancellationToken = default)
    {
        await WriteProfileInternalAsync(path, profile, controller, "Profile Zip Writing started!",
            writer => WriteLiveProfileContent(writer, profile, controller, progress, cancellationToken));
    }
    
    /// <summary>
    /// Writes an empty <see cref="ProfileMetadata"/> into a compressed file type.
    /// </summary>
    /// <param name="path">The path this profile will be written at (MUST be a directory).</param>
    /// <param name="profile">The profile itself to be written.</param>
    /// <param name="controller">The environment controller for preventing malicious paths from force-copying things outside the game folder.</param>
    /// <returns>A new instance of <see cref="ProfileMetadata"/> that contains no storage data, or <see langword="null"/> if the writing failed.</returns>
    /// <exception cref="ArgumentException">If the path given is not a directory, this error is raised.</exception>
    public async Task<ProfileMetadata?> WriteEmptyProfileToAsync(string path, ProfileMetadata profile, GameEnvironmentController controller)
    {
        var clearedMetadata = new ProfileMetadata(profile, true);
        try
        {
            await WriteProfileInternalAsync(path, clearedMetadata, controller, "Empty Profile Zip Writing started!",
                WriteEmptyProfileContent);
            return clearedMetadata;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to write empty profile '{Profile}'.", profile.Name);
            return null;
        }
    }
    
    /// <summary>
    /// Common internal method for writing profiles with different content strategies.
    /// Throws when the profile could not be written so callers can react accordingly.
    /// </summary>
    private async Task WriteProfileInternalAsync(string path, ProfileMetadata profile, GameEnvironmentController controller,
        string startMessage, Action<IWriter> contentWriter)
    {
        var deletionSuffix = string.Concat("_ToDeletion_", Guid.NewGuid().ToString().AsSpan(0, 6));
        
        if (!Directory.Exists(path))
            throw new ArgumentException("Given path is not a directory.", nameof(path));

        _logger.Information("{startMessage}", startMessage);
        string desiredPath = Path.Combine(path, profile.Name), desiredDeletionPath = desiredPath + deletionSuffix;
        var movedOriginal = false;

        try
        {
            using var temporaryDirectory = controller.CreateTempSubdirectory(_logger);
            var profileRootDirectory = Directory.CreateDirectory(
                Path.Combine(temporaryDirectory.DirectoryInfo.FullName, profile.Name)
            );
            
            // --- Write compressed content ---
            var zipPathToWrite = Path.Combine(profileRootDirectory.FullName,
                $"{profile.Name}{Constants.ProfileDefaultExtension}");
            _logger.Information("Writing profile's content to '{zipPathToWrite}'...", zipPathToWrite);
            await using (var fileStream = new FileStream(zipPathToWrite, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                using var writer = WriterFactory.OpenWriter(fileStream, CompressedExtension,
                    WriterOptions.ForZip());
                contentWriter(writer);
            }

            cancellationTokenCheck();
            
            // --- Write metadata file (after content, so file lists are populated) ---
            var metadataPath = Path.Combine(profileRootDirectory.FullName, Constants.ProfileMetadataFileName);
            _logger.Information("Writing metadata file to '{metadata}'...", metadataPath);
            await File.WriteAllTextAsync(metadataPath, profile.Serialize());

            // Move final directory to target location
            _logger.Information("Moving base directory '{ogPath}' to '{destPath}'...", profileRootDirectory.FullName, desiredPath);
            
            // If the directory exists, rename to something temporary.
            if (Directory.Exists(desiredPath))
            {
                if (Directory.Exists(desiredDeletionPath))
                    Directory.Delete(desiredDeletionPath, true);
                Directory.Move(desiredPath, desiredDeletionPath);
                movedOriginal = true;
            }
            
            // Move the new directory to the path.
            profileRootDirectory.MoveTo(desiredPath);
            
            _logger.Information("Successfully written profile!");
            return;

            void cancellationTokenCheck() { /* cancellation is checked inside content writer */ }
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to create the profile content.");
            
            // If the target was renamed away, restore it.
            try
            {
                if (movedOriginal && Directory.Exists(desiredDeletionPath) && !Directory.Exists(desiredPath))
                    Directory.Move(desiredDeletionPath, desiredPath);
            }
            catch (Exception restoreException)
            {
                _logger.Error(restoreException, "Failed to restore profile directory after write failure.");
            }

            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(desiredDeletionPath))
                    Directory.Delete(desiredDeletionPath, true);
            }
            catch 
            { 
                // suppress
            }
        }
    }

    /// <summary>
    /// Writes the content for a full profile with mods, configs, and patchers.
    /// </summary>
    private void WriteLiveProfileContent(IWriter writer, ProfileMetadata profile, GameEnvironmentController controller,
        IProgress<ProgressReport>? progress, CancellationToken cancellationToken)
    {
        _logger.Information("Writing live profile content for profile {ProfileName}", profile.Name);
        var gameRoot = controller.CurrentEnvironment!.RootPath.BasePath;

        var pluginsDir = controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PluginsFolder);
        var configsDir = controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.ConfigFolder);
        var patchersDir = controller.SearchAbsolutePath(Constants.BepInExFolderName, Constants.PatchersFolder);

        // Collect every asset directory referenced by the profile's mods (deduplicated).
        var assetDirs = new List<string>();
        foreach (var modData in profile.ModDataFiles)
        {
            foreach (var asset in modData.Assets)
            {
                var assetDir = controller.SearchAbsolutePath(asset.MovedAsset);
                if (!assetDirs.Any(d => string.Equals(d, assetDir, StringComparison.OrdinalIgnoreCase)))
                    assetDirs.Add(assetDir);
            }
        }

        var totalOps = assetDirs.Count(p => Directory.Exists(p) || File.Exists(p))
                       + (Directory.Exists(pluginsDir) ? 1 : 0)
                       + (Directory.Exists(configsDir) ? 1 : 0)
                       + (Directory.Exists(patchersDir) ? 1 : 0);
        var completed = 0;
        var writtenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _logger.Information("Total write operations counted: {TotalOps}", totalOps);

        // Write assets (relative to the game root so extraction can place them back correctly).
        foreach (var assetDir in assetDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(assetDir))
            {
                WriteFileTree(writer, assetDir, gameRoot, writtenEntries, null);
            }
            else if (File.Exists(assetDir))
            {
                WriteRelativeFile(writer, assetDir, gameRoot, writtenEntries);
            }
            else
            {
                _logger.Warning("Asset path does not exist, skipping: {AssetDir}", assetDir);
                continue;
            }

            completed++;
            progress?.Report(new ProgressReport(completed, totalOps, "Writing asset", Path.GetFileName(assetDir)));
        }

        // Write the Plugins folder.
        profile.ConfigurationFiles.Clear();
        profile.PatcherFiles.Clear();
        TryToWriteDirectoryIfValid(pluginsDir, null);
        TryToWriteDirectoryIfValid(configsDir, profile.ConfigurationFiles);
        TryToWriteDirectoryIfValid(patchersDir, profile.PatcherFiles);

        _logger.Information("Finished writing live profile content. Total operations completed: {Completed}", completed);
        return;

        void TryToWriteDirectoryIfValid(string directoryPath, List<string>? fileCollectionToAdd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(directoryPath))
            {
                _logger.Warning("Directory does not exist, skipping: {DirectoryPath}", directoryPath);
                return;
            }

            _logger.Information("Writing directory contents: {DirectoryPath}", directoryPath);
            WriteFileTree(writer, directoryPath, gameRoot, writtenEntries, fileCollectionToAdd, skipPatcherIndex: true);

            completed++;
            progress?.Report(new ProgressReport(completed, totalOps, "Writing directory", Path.GetFileName(directoryPath)));
        }
    }

    private void WriteFileTree(IWriter writer, string directoryPath, string gameRootPath,
        HashSet<string> writtenEntries, List<string>? relativeFilesToAdd, bool skipPatcherIndex = false)
    {
        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            if (skipPatcherIndex)
            {
                var relativeToPatchers = Path.GetRelativePath(directoryPath, file);
                if (relativeToPatchers.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Any(segment => segment.Equals(Constants.PatchersIndexFolder, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }

            var relativePath = ToArchiveKey(Path.GetRelativePath(gameRootPath, file));
            relativeFilesToAdd?.Add(relativePath);
            WriteRelativeFile(writer, file, gameRootPath, writtenEntries, relativePath);
        }
    }

    private static void WriteRelativeFile(IWriter writer, string file, string gameRootPath,
        HashSet<string> writtenEntries, string? precomputedKey = null)
    {
        var key = precomputedKey ?? ToArchiveKey(Path.GetRelativePath(gameRootPath, file));
        if (!writtenEntries.Add(key)) return;
        writer.Write(key, file);
    }

    private static string ToArchiveKey(string relativePath) =>
        relativePath.Replace('\\', '/').TrimStart('/');

    /// <summary>
    /// Writes the content for an empty profile with just directory structure.
    /// </summary>
    private void WriteEmptyProfileContent(IWriter writer)
    {
        // An empty profile intentionally contains no entries: on extraction the profile's
        // managed folders are cleared and recreated empty. Some tools expect at least one
        // entry in a zip, so write a harmless marker outside of the game-managed paths.
        using var empty = new MemoryStream();
        writer.Write($"{Constants.App_RootFolder}/.empty-profile", empty);
    }
}
