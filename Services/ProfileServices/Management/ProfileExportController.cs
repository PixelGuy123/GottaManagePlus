using GottaManagePlus.Interfaces.ProfileManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Services.ProfileServices.Extractors;
using GottaManagePlus.Services.ProfileServices.Readers;
using GottaManagePlus.Services.ProfileServices.Writers;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ProfileServices.Management;

public class ProfileExportController(
    ProfileExporter exporter,
    ProfileExportReader exportReader,
    ProfileExportExtractor exportExtractor,
    GameEnvironmentController controller,
    ProfileRepository repository,
    ILogger logger
    ) : IProfileExportController
{
    // ----- Private -----
    private readonly ProfileExporter _exporter = exporter;
    private readonly ProfileExportReader _exportReader = exportReader;
    private readonly ProfileExportExtractor _exportExtractor = exportExtractor;
    private readonly GameEnvironmentController _controller = controller;
    private readonly ProfileRepository _repository = repository;
    private readonly ILogger _logger = logger;

    // ----- Public -----
    /// <summary>
    /// Exports a <see cref="ProfileMetadata"/> instance in the format of <c>.gmpProfile</c>.
    /// </summary>
    /// <param name="profile">The profile to be compressed.</param>
    /// <returns><see langword="true"/> if the profile was exported; otherwise <see langword="false"/>.</returns>
    public bool ExportProfile(ProfileMetadata profile)
    {
        _logger.Information("Exporting profile '{profile}'...", profile.Name);
        try
        {
            // Get the path to export the profile to.
            var exportFolder = _controller.GetOrCreateProfilesExportFolderPath();

            // Export profile to directory.
            return _exporter.ExportProfileTo(exportFolder, profile, _controller);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to export profile '{profile}'.", profile.Name);
            return false;
        }
    }

    /// <summary>
    /// Reads a <c>.gmpProfile</c> file and returns its metadata if it has one.
    /// </summary>
    /// <param name="path">The path to be scanned.</param>
    /// <returns><see cref="ProfileMetadata"/> object if a metadata is found on the archive; otherwise, <see langword="null"/>.</returns>
    public ProfileMetadata? ReadExportedProfile(string path)
    {
        _logger.Information("Reading exported profile '{profile}'...", Path.GetFileName(path));
        return _exportReader.ReadExportedProfile(path);
    }

    /// <summary>
    /// Extracts a <c>.gmpProfile</c> file to its respective location in the game's directory.
    /// </summary>
    /// <param name="path">The path to the <c>.gmpProfile</c> file.</param>
    /// <returns><see langword="true"/> if the profile was imported; otherwise <see langword="false"/>.</returns>
    public bool ExtractExportedProfile(string path)
    {
        // Get the ProfileMetadata.
        _logger.Information("Extracting .gmpProfile from '{profilePath}'...", Path.GetFileName(path));
        var metadata = ReadExportedProfile(path);
        if (metadata == null)
        {
            _logger.Warning("Given .gmpProfile file has no valid metadata.");
            return false;
        }

        if (!ProfileNameUtils.IsValidName(metadata.Name))
        {
            _logger.Warning("Exported profile contains an invalid profile name: '{Name}'.", metadata.Name);
            return false;
        }

        // Reject duplicates (both in-memory and leftover directories on disk).
        if (_repository.TryGet(metadata.Name, out _))
        {
            _logger.Warning("A profile named '{profile}' already exists.", metadata.Name);
            return false;
        }

        // Get the profiles' folder.
        var profilesFolder = _controller.GetOrCreateProfilesFolderPath();
        var finalDestination = _controller.SearchAbsolutePath(profilesFolder, metadata.Name);
        if (Directory.Exists(finalDestination) || File.Exists(finalDestination))
        {
            _logger.Warning("Profile directory already exists on disk: '{path}'.", finalDestination);
            return false;
        }

        // Extract to a temporary directory first so a failed/corrupt archive leaves
        // neither a half-extracted directory nor a dangling repository entry.
        DirectoryInfo? tempProfileDir = null;
        var movedToFinalDestination = false;
        using var tempDir = _controller.CreateTempSubdirectory(_logger);
        try
        {
            tempProfileDir = new DirectoryInfo(Path.Combine(tempDir.DirectoryInfo.FullName, "profile"));
            if (!_exportExtractor.ExtractExportedProfile(tempProfileDir.FullName, path))
                return false;

            if (!tempProfileDir.Exists)
                return false;

            // Move extracted content into the profiles folder.
            tempProfileDir.MoveTo(finalDestination);
            tempProfileDir = null;
            movedToFinalDestination = true;

            // Add it to the repository.
            if (!_repository.Add(metadata))
            {
                _logger.Warning("Failed to include '{profile}' in repository!", metadata.Name);
                CleanupImportedDirectory();
                return false;
            }

            return true;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to import exported profile '{profile}'.", Path.GetFileName(path));
            // Never leave a dangling profile directory that is not registered in the repository.
            if (movedToFinalDestination) CleanupImportedDirectory();
            return false;
        }

        void CleanupImportedDirectory()
        {
            try
            {
                if (Directory.Exists(finalDestination)) Directory.Delete(finalDestination, true);
                else if (File.Exists(finalDestination)) File.Delete(finalDestination);
            }
            catch (Exception e)
            {
                _logger.Warning(e, "Failed to clean up imported profile directory '{path}'.", finalDestination);
            }
        }
    }
}
