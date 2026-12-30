using GottaManagePlus.Interfaces.ProfileManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using Serilog;

namespace GottaManagePlus.Services.ProfileServices;

public sealed class ProfileManager(
    IEnvironmentToLocalParser environmentSaver,
    ILocalToEnvironmentParser profileExtractor,
    IProfileStorageScanner profileScanner,
    IProfileCreator creator,
    ProfileRepository repository,
    ILogger logger)
{
    // ---- Private -----
    private readonly IEnvironmentToLocalParser _environmentSaver = environmentSaver;
    private readonly ILocalToEnvironmentParser _profileExtractor = profileExtractor;
    private readonly IProfileStorageScanner _profileScanner = profileScanner;
    private readonly IProfileCreator _creator = creator;
    private readonly ProfileRepository _repository = repository;
    private readonly ILogger _logger = logger;

    // ---- Public ----
    /// <summary>
    /// The currently active <see cref="ProfileMetadata"/>.
    /// </summary>
    public ProfileMetadata? ActiveProfile { get; private set; }

    /// <summary>
    /// Invoked every time the <see cref="ProfileManager.ActiveProfile"/> is changed.
    /// </summary>
    public event ProfileUpdateListener? OnActiveProfileUpdate;
    public delegate void ProfileUpdateListener(ProfileMetadata? newActiveProfile);

    /// <summary>
    /// Sets a new profile to the <see cref="ProfileManager"/>.
    /// </summary>
    /// <param name="newProfile">The new profile instance.</param>
    /// <param name="progress">The progress to be reported.</param>
    /// <param name="saveCurrentProfile">Whether the currently active profile should be saved before switching.</param>
    /// <returns><see langword="true"/> if the exchanging is a success; otherwise, <see langword="false"/>.</returns>
    public async Task<bool> SetActiveProfile(ProfileMetadata newProfile, IProgress<ProgressReport>? progress, bool saveCurrentProfile = true)
    {
        _logger.Information("Switching from profile '{oldProfile}' to '{newProfile}'...", ActiveProfile?.Name, newProfile.Name);
        var previousProfile = ActiveProfile;

        // Saves the current profile (unless explicitly skipped, e.g. while deleting it).
        if (saveCurrentProfile)
        {
            try
            {
                await SaveActiveProfile(progress);
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to save the active profile before switching.");
                return false;
            }
        }

        // Tries to extract new profile.
        var success = await _profileExtractor.ExtractProfileToEnvironmentAsync(newProfile, progress,
            previousProfile: previousProfile);
        if (!success)
        {
            _logger.Warning("Profile switch failed! The previous environment was kept.");
            return false;
        }

        // Set new profile as active.
        ActiveProfile = newProfile;
        OnActiveProfileUpdate?.Invoke(newProfile);

        // Important Post-Update: refresh the profile metadata (mod scan etc.) and persist it.
        try
        {
            await _environmentSaver.SaveEnvironmentToProfileAsync(newProfile, progress);
        }
        catch (Exception e)
        {
            // The switch itself succeeded; a metadata refresh failure should not revert it.
            _logger.Warning(e, "Failed to refresh profile metadata after switching to '{Profile}'.", newProfile.Name);
        }

        _logger.Information("Profile switch done successfully!");
        return true;
    }

    /// <summary>
    /// Saves the current environment to the active profile.
    /// </summary>
    /// <param name="progress">The progress to be reported.</param>
    public async Task SaveActiveProfile(IProgress<ProgressReport>? progress)
    {
        if (ActiveProfile == null || !_repository.TryGet(ActiveProfile.Name, out _)) return;
        await _environmentSaver.SaveEnvironmentToProfileAsync(ActiveProfile, progress);
    }

    /// <summary>
    /// Updates the repository of profiles by checking the local storage.
    /// </summary>
    /// <param name="preferredProfile">The preferred profile to be chosen after the process if possible.</param>
    /// <param name="updateProfileDataBeforeSwitch">If <see langword="true"/>, the target profile receives the current environment before loading in.</param>
    /// <param name="forceExtract">If <see langword="true"/>, the target profile is extracted into the current environment even when it is already marked as active (for example after the game folder changed).</param>
    /// <param name="progress">The progress to be reported.</param>
    public async Task<bool> UpdateProfileRepository(string? preferredProfile, bool updateProfileDataBeforeSwitch, bool forceExtract, IProgress<ProgressReport>? progress)
    {
        // Progress report.
        progress?.Report(new ProgressReport("Updating Profiles", "Scanning local storage..."));

        // Make a copy of the profiles in case of error.
        var safeProfileListCopy = new List<ProfileMetadata>(_repository.GetAll());
        var previousActiveProfile = ActiveProfile;

        try
        {
            // Reloads the repository.
            _profileScanner.ScanAndLoadProfiles();

            // If the repository is empty, create a default profile from the current environment.
            if (_repository.IsEmpty)
            {
                var profile = await _creator.CreateProfileFromCurrentEnvironment(ProfileMetadata.DefaultName, progress);
                if (profile == null)
                {
                    _logger.Error("Failed to create the default profile.");
                    RollbackRepository();
                    return false;
                }

                ActiveProfile = profile;
                OnActiveProfileUpdate?.Invoke(profile);
                return true;
            }

            // Determine which profile should become active.
            ProfileMetadata targetProfile;
            if (!string.IsNullOrEmpty(preferredProfile) && _repository.TryGet(preferredProfile, out var preferred))
                targetProfile = preferred;
            else
                targetProfile = _repository.GetAll()[0];

            // If this is true, the profile receives the new environment before loading in.
            if (updateProfileDataBeforeSwitch)
            {
                _logger.Information("Updating profile's data before switch...");
                await _environmentSaver.SaveEnvironmentToProfileAsync(targetProfile, progress);
            }

            // Switch to that profile. If the profile is already active and its data was not
            // overwritten, there is nothing left to extract.
            var alreadyActive = previousActiveProfile != null &&
                                string.Equals(previousActiveProfile.Name, targetProfile.Name, StringComparison.OrdinalIgnoreCase);
            if (alreadyActive && !updateProfileDataBeforeSwitch && !forceExtract)
            {
                ActiveProfile = targetProfile;
                OnActiveProfileUpdate?.Invoke(targetProfile);
                return true;
            }

            if (!await SetActiveProfile(targetProfile, progress, saveCurrentProfile: false))
            {
                _logger.Error("Failed to activate profile '{Profile}' while updating the repository.", targetProfile.Name);
                RollbackRepository();
                return false;
            }

            return true;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Error while updating profile list.");
            RollbackRepository();
            return false;
        }

        void RollbackRepository()
        {
            _repository.Clear();
            safeProfileListCopy.ForEach(p => _repository.Add(p));
            ActiveProfile = previousActiveProfile;
        }
    }
}
