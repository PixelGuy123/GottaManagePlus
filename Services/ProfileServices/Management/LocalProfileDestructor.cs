using GottaManagePlus.Interfaces.ProfileManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ProfileServices.Management;

public sealed class LocalProfileDestructor(
    GameEnvironmentController controller,
    ProfileManager manager,
    ProfileRepository repository,
    ILogger logger) : IProfileDestructor
{
    // ----- Private -----
    private readonly GameEnvironmentController _controller = controller;
    private readonly ProfileManager _manager = manager;
    private readonly ProfileRepository _repository = repository;
    private readonly ILogger _logger = logger;

    // ----- Public -----
    /// <summary>
    /// Deletes a profile from the repository and physically.
    /// </summary>
    /// <param name="metadata">The metadata to be deleted.</param>
    /// <param name="progress">The progress to be reported.</param>
    /// <returns><see langword="true"/> if the profile was deleted; otherwise <see langword="false"/>.</returns>
    public async Task<bool> DeleteProfile(ProfileMetadata metadata, IProgress<ProgressReport>? progress)
    {
        // The metadata must exist inside the repository and there must be more than one profile.
        if (_repository.Count <= 1 || !_repository.TryGet(metadata.Name, out var storedProfile))
            return false;

        try
        {
            var isActive = _manager.ActiveProfile != null &&
                           string.Equals(_manager.ActiveProfile.Name, storedProfile.Name, StringComparison.OrdinalIgnoreCase);

            // Never leave the active profile pointing to a deleted profile. Switch to another
            // profile first without saving the one being deleted.
            if (isActive)
            {
                var replacement = _repository.GetAll()
                    .FirstOrDefault(p => !string.Equals(p.Name, storedProfile.Name, StringComparison.OrdinalIgnoreCase));
                if (replacement == null) return false;

                if (!await _manager.SetActiveProfile(replacement, progress, saveCurrentProfile: false))
                {
                    _logger.Error("Could not switch away from '{Profile}' before deleting it.", storedProfile.Name);
                    return false;
                }
            }

            // Delete physically the profile from the profiles' folder.
            _logger.Information("Deleting '{profile}'...", storedProfile.Name);
            var metadataPath = storedProfile.GetPhysicalPath(_controller);
            if (Directory.Exists(metadataPath))
                Directory.Delete(metadataPath, recursive: true);

            // Then, delete the profile from the repository.
            _repository.Delete(storedProfile);
            _logger.Information("Profile deleted successfully.");
            return true;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to delete profile '{Profile}'.", storedProfile.Name);
            return false;
        }
    }
}
