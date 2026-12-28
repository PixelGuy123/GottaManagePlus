using GottaManagePlus.Interfaces.ProfileManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Services.ProfileServices.Writers;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ProfileServices.Management;

public sealed class LocalProfileCreator(
    ProfileRepository repository,
    ProfileZipWriter zipWriter,
    IEnvironmentToLocalParser environmentSaver,
    GameEnvironmentController controller,
    ILogger logger
    ) : IProfileCreator
{
    // ---- Private -----
    private readonly ProfileRepository _repository = repository;
    private readonly ProfileZipWriter _zipWriter = zipWriter;
    private readonly IEnvironmentToLocalParser _environmentSaver = environmentSaver;
    private readonly GameEnvironmentController _controller = controller;
    private readonly ILogger _logger = logger;

    // ---- Public ----
    /// <summary>
    /// Creates a new empty profile to the local storage.
    /// </summary>
    /// <param name="basicMetadataReference">
    /// The basic <see cref="ProfileMetadata"/> instance to represent
    /// non-storage data.
    /// </param>
    public async Task<ProfileMetadata?> CreateProfile(ProfileMetadata basicMetadataReference)
    {
        var name = basicMetadataReference.Name;
        _logger.Information("Creating new empty Profile '{Name}'", name);

        if (!ProfileNameUtils.IsValidName(name))
        {
            _logger.Warning("Invalid profile name '{Name}'.", name);
            return null;
        }

        // Do not overwrite an existing profile (neither in the repository nor on disk).
        if (_repository.TryGet(name, out _))
        {
            _logger.Warning("A profile named '{Name}' already exists.", name);
            return null;
        }

        var profilesFolder = _controller.GetOrCreateProfilesFolderPath(_logger);
        var targetPath = _controller.SearchAbsolutePath(profilesFolder, name);
        if (Directory.Exists(targetPath))
        {
            _logger.Warning("A profile directory named '{Name}' already exists on disk.", name);
            return null;
        }

        // Create a new empty profile.
        _logger.Information("Writing profile to disk...");
        var clearedMetadata = await _zipWriter.WriteEmptyProfileToAsync(profilesFolder, basicMetadataReference, _controller);
        if (clearedMetadata == null)
            return null;

        // Add that profile to the database.
        if (_repository.Add(clearedMetadata))
            return clearedMetadata;

        // Should not happen (checked above), but roll back if it does.
        try
        {
            if (Directory.Exists(targetPath)) Directory.Delete(targetPath, true);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "Failed to clean up profile directory after failed registration.");
        }

        return null;
    }
    
    /// <summary>
    /// Creates a new profile by using the current environment's data.
    /// </summary>
    /// <param name="name">The name of the new profile.</param>
    /// <param name="progress">The progress report.</param>
    /// <returns>A new instance of <see cref="ProfileMetadata"/> if it is successfully written; otherwise <see langword="null"/>.</returns>
    public async Task<ProfileMetadata?> CreateProfileFromCurrentEnvironment(string name, IProgress<ProgressReport>? progress)
    {
        _logger.Information("Creating new profile '{Name}' from current environment", name);

        if (!ProfileNameUtils.IsValidName(name) || _repository.TryGet(name, out _))
        {
            _logger.Warning("Cannot create profile '{Name}' (invalid name or duplicate).", name);
            return null;
        }

        var profilesFolder = _controller.GetOrCreateProfilesFolderPath(_logger);
        var targetPath = _controller.SearchAbsolutePath(profilesFolder, name);
        if (Directory.Exists(targetPath))
        {
            _logger.Warning("Profile directory '{Path}' already exists on disk.", targetPath);
            return null;
        }

        var metadata = new ProfileMetadata { Name = name };
        try
        {
            // Populate the current game state (configs, patchers, mods) into the profile and write it.
            await _environmentSaver.SaveEnvironmentToProfileAsync(metadata, progress);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to create profile '{Name}' from the current environment.", name);
            try
            {
                if (Directory.Exists(targetPath)) Directory.Delete(targetPath, true);
            }
            catch
            {
                // suppress cleanup failures
            }
            return null;
        }

        if (!_repository.Add(metadata))
        {
            _logger.Warning("Failed to add profile '{Name}' to repository.", name);
            return null;
        }

        return metadata;
    }
}
