using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GottaManagePlus.Factories;
using GottaManagePlus.Interfaces;
using GottaManagePlus.Services;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using GottaManagePlus.Interfaces.GameEnvironment;
using GottaManagePlus.Interfaces.ProfileManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Models.UI;
using GottaManagePlus.Services.ExplorerServices;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Services.ProfileServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDialogProvider
{
    private readonly PageFactory? _pageFactory;
    private readonly DialogService _dialogService = null!;
    private readonly GameEnvironmentController _gameEnvironmentController = null!;
    private readonly SettingsService _settingsService = null!;
    private readonly ProfileManager _profileManager = null!;
    private readonly ApplicationManager _applicationManager = null!;
    private readonly IProfileExportController _profileExportController = null!;
    private readonly IProfileDestructor _profileDestructor = null!;
    private readonly IProfileCreator _profileCreator = null!;
    private readonly IProfileCloner _profileCloner = null!;
    private readonly FilePicker _filePicker = null!;
    private readonly DirectoryLauncher _directoryLauncher = null!;
    private readonly ProfileRepository _profileRepository = null!;
    private readonly BepInExInstaller _bepInExInstaller = null!;
    private readonly GameLaunchService _gameLaunchService = null!;

    // Serializes environment/profile initialization work; only one loading dialog at a time.
    private readonly SemaphoreSlim _environmentOperationLock = new(1, 1);
    private bool _isInitializing;
    private bool _initializationStarted;

    // Observable Properties
    [ObservableProperty]
    public partial PageViewModel? CurrentPage { get; set; }

    [ObservableProperty]
    public partial DialogViewModel? Dialog { get; set; }

    [ObservableProperty] 
    public partial bool SideMenuOpen { get; set; } = Design.IsDesignMode;

    [ObservableProperty]
    public partial bool ExecutablePathSet { get; set; } = Design.IsDesignMode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteProfileUiCommand))]
    public partial int ProfileCount { get; set; }

    [ObservableProperty]
    public partial ProfileMetadata? SelectedProfile { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<ProfileMetadata>? ProfileMetadataCollection { get; set; }

    // Update Value
    partial void OnProfileMetadataCollectionChanged(ObservableCollection<ProfileMetadata>? value) =>
        ProfileCount = value?.Count ?? 0;

    [RelayCommand]
    public void ToggleSideMenu() => SideMenuOpen = !SideMenuOpen;

    [RelayCommand]
    public void GoToHome()
    {
        if (ExecutablePathSet)
            GoTo<MyModsViewModel>();
    }

    [RelayCommand]
    public void GoToSettings() => GoTo<SettingsViewModel>();

    [RelayCommand]
    public async Task RevealAboutSection() => await RevealAboutSectionUi();

    [RelayCommand]
    public async Task CreateProfileUi() => await CreateProfileUiAsync();
    
    [RelayCommand]
    public async Task DeleteProfileUi() => await DeleteProfileMetadataUiAsync(_profileManager.ActiveProfile!);
    
    [RelayCommand]
    public async Task ExportProfileUi() => await ExportProfileMetadata(_profileManager.ActiveProfile!);

    [RelayCommand]
    public async Task SwitchToProfileUi(ProfileMetadata profile) => await SwitchProfileUiAsync(profile);

    [RelayCommand]
    public async Task PlayGame() => await PlayGameAsync();

    // For Designer only
    public MainWindowViewModel()
    {
        if (!Design.IsDesignMode) return;

        CurrentPage = new MyModsViewModel(); // Default page
        ProfileMetadataCollection = [ProfileMetadata.Default, ProfileMetadata.Default];
        ProfileMetadataCollection[1].Name = "Secondary Default";
        ProfileCount = ProfileMetadataCollection.Count;
        SelectedProfile = ProfileMetadataCollection[0];
    }

    // Constructor
    public MainWindowViewModel(
        PageFactory pageFactory,
        DialogService dialogService,
        GameEnvironmentController gameEnvironmentController,
        SettingsService settingsService,
        ProfileRepository profileRepository,
        ProfileManager profileManager,
        ApplicationManager applicationManager,
        IProfileExportController profileExportController,
        IProfileDestructor profileDestructor,
        IProfileCreator profileCreator,
        IProfileCloner profileCloner,
        FilePicker filePicker,
        DirectoryLauncher directoryLauncher,
        BepInExInstaller bepInExInstaller,
        GameLaunchService gameLaunchService)
    {
        _pageFactory = pageFactory;
        _dialogService = dialogService;
        _gameEnvironmentController = gameEnvironmentController;
        _settingsService = settingsService;
        _profileManager = profileManager;
        _applicationManager = applicationManager;
        _profileExportController = profileExportController;
        _profileDestructor = profileDestructor;
        _profileCreator = profileCreator;
        _profileCloner = profileCloner;
        _filePicker = filePicker;
        _directoryLauncher = directoryLauncher;
        _profileRepository = profileRepository;
        _bepInExInstaller = bepInExInstaller;
        _gameLaunchService = gameLaunchService;

        // Cache on start
        _dialogService.GetDialog<AppInfoDialogViewModel>();

        // Initial snapshot of the profiles list (refreshed once the environment is ready).
        ProfileMetadataCollection = new ObservableCollection<ProfileMetadata>(_profileRepository.GetAll());

        // React to environment changes made after startup (e.g. from the Settings page).
        gameEnvironmentController.OnEnvironmentUpdate += HandleEnvironmentUpdate;

        // Keep profile UI state in sync with the active profile.
        _profileManager.OnActiveProfileUpdate += HandleActiveProfileUpdate;
    }

    // ---- Public ----

    /// <summary>
    /// Initializes the window once it has been opened: sets up the game environment, loads the
    /// profile repository and selects the initial page. Must be invoked on the UI thread.
    /// </summary>
    public async Task InitializeAsync()
    {
        if (_initializationStarted) return;
        _initializationStarted = true;
        _isInitializing = true;

        try
        {
            if (!await _environmentOperationLock.WaitAsync(0))
                return;

            try
            {
                var savedPath = _settingsService.CurrentSettings.BaldiPlusExecutablePath;
                _gameEnvironmentController.SetNewEnvironment(savedPath);

                var environment = _gameEnvironmentController.CurrentEnvironment;
                ExecutablePathSet = environment != null && !string.IsNullOrEmpty(environment.ExecutablePath.BasePath);

                if (ExecutablePathSet && environment != null)
                {
                    // Check whether the game folder changed since the last session (Adapt vs Ignore).
                    var adaptToEnvironment = await UpdateEnvironmentSnapshot(true);
                    await UpdateProfileRepository(adaptToEnvironment, forceExtract: false);

                    if (_profileManager.ActiveProfile != null)
                    {
                        // Profile extraction may have changed the folder; keep the snapshot in sync.
                        await UpdateEnvironmentSnapshot(false);
                        CurrentPage = _pageFactory!.GetPageViewModel<MyModsViewModel>();
                    }
                }
                else
                {
                    // Otherwise, force the user to set the path manually.
                    var settings = _pageFactory!.GetPageViewModel<SettingsViewModel>();
                    CurrentPage = settings;

                    // Display that one needed dialog
                    settings.DisplayGameFolderRequirementFolder();
                }
            }
            finally
            {
                _environmentOperationLock.Release();
            }
        }
        catch (Exception e)
        {
            Log.Logger.Error(e, "Failed to initialize the main window.");
            try
            {
                var settings = _pageFactory!.GetPageViewModel<SettingsViewModel>();
                CurrentPage = settings;
                await _dialogService.NotifyUser(Constants.FailDialog,
                    $"GMP failed to initialize the game environment properly.\nIf this issue persists, try:\n{Constants.CommonIssuesSolution}");
            }
            catch
            {
                // Ignore secondary failures while showing the initialization error.
            }
        }
        finally
        {
            _isInitializing = false;
        }
    }

    public async Task<bool> HandleSettingsSave(bool promptCancelOption)
    {
        // Update snapshot (only when an environment is loaded).
        if (_gameEnvironmentController.CurrentEnvironment != null)
            await UpdateEnvironmentSnapshot(false);

        // Loading dialog for saving active profile
        if (!(_profileRepository.IsEmpty || // Or, if there are no profiles to save, skip this dialog
              _gameEnvironmentController.CurrentEnvironment == null ||
              await _dialogService.GenerateBooleanLoadingProcess(
                  "Failed to save the active profile!",
                  null,
                  "Saving current active profile...", null,
                  (Delegate)_profileManager.SaveActiveProfile)))
        {
            // If the option is not available, just return true and close anyway.
            if (!promptCancelOption) return true;

            return await _dialogService.PromptUserQuestion(
                "Failed to save settings!",
                "Are you sure you still want to leave the application without saving changes?");
        }

        // Then, one for saving settings
        var settingsSaved = await _dialogService.GenerateBooleanLoadingProcess(
            !promptCancelOption ? null : "Failed to save the settings. You can try again.",
            null,
            "Saving settings...", null, (Delegate)_settingsService.SaveAsync);

        if (settingsSaved) return true;
        if (!promptCancelOption) return true;

        return await _dialogService.PromptUserQuestion(
            "Failed to save settings!",
            "Are you sure you still want to leave the application without saving changes?");
    }

    // ----- Private -----

    #region Main Window

    private void HandleActiveProfileUpdate(ProfileMetadata? newProfile)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyActiveProfileUpdate(newProfile);
        else
            Dispatcher.UIThread.Post(() => ApplyActiveProfileUpdate(newProfile));
    }

    private void ApplyActiveProfileUpdate(ProfileMetadata? newProfile)
    {
        // Update profile count / list
        SelectedProfile = newProfile ?? _profileManager.ActiveProfile;
        ProfileMetadataCollection = new ObservableCollection<ProfileMetadata>(_profileRepository.GetAll());

        // Update settings
        _settingsService.Update(settings =>
            settings.CurrentProfileSet = newProfile?.Name ?? ProfileMetadata.DefaultName);
    }

    private void HandleEnvironmentUpdate(IGameEnvironment? newEnvironment, IGameEnvironment? previousEnvironment)
    {
        // Startup/initialization drives its own sequential flow.
        if (_isInitializing) return;

        if (newEnvironment == null)
        {
            ExecutablePathSet = false;
            return;
        }

        var previouslyPathSet = ExecutablePathSet;
        ExecutablePathSet = !string.IsNullOrEmpty(newEnvironment.ExecutablePath.BasePath);

        // Re-setting the same environment (e.g. saving unrelated settings) requires no work.
        if (previousEnvironment != null && IsSameEnvironment(newEnvironment, previousEnvironment))
            return;

        // Defer the asynchronous work until the current UI operation (such as the settings save
        // dialog) has fully completed, so loading dialogs never overlap.
        Dispatcher.UIThread.Post(
            () => _ = HandleEnvironmentChangedAsync(previouslyPathSet, newEnvironment),
            DispatcherPriority.Background);
    }

    private static bool IsSameEnvironment(IGameEnvironment first, IGameEnvironment second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first.RootPath.BasePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(second.RootPath.BasePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task HandleEnvironmentChangedAsync(bool previouslyPathSet, IGameEnvironment environment)
    {
        if (_isInitializing) return;
        if (!await _environmentOperationLock.WaitAsync(0)) return;

        try
        {
            // A newer environment may have replaced this one while the work was queued.
            if (!ReferenceEquals(_gameEnvironmentController.CurrentEnvironment, environment)) return;

            // Snapshot question: Adapt (keep the current folder's mods) or Ignore (load profile content).
            var adaptToEnvironment = await UpdateEnvironmentSnapshot(true);
            await UpdateProfileRepository(adaptToEnvironment, forceExtract: previouslyPathSet);

            if (_profileManager.ActiveProfile == null) return;

            // Profile extraction may have changed the folder; keep the snapshot in sync.
            await UpdateEnvironmentSnapshot(false);

            // First-time setup: leave the Settings page and show the mods.
            if (!previouslyPathSet && CurrentPage is not MyModsViewModel)
                CurrentPage = _pageFactory!.GetPageViewModel<MyModsViewModel>();
        }
        catch (Exception e)
        {
            Log.Logger.Error(e, "Failed to handle the game environment change.");
        }
        finally
        {
            _environmentOperationLock.Release();
        }
    }

    private async Task PlayGameAsync()
    {
        var environment = _gameEnvironmentController.CurrentEnvironment;
        if (environment == null || !ExecutablePathSet)
        {
            await _dialogService.NotifyUser(Constants.WarningDialog,
                "The Baldi's Basics Plus folder is not set. Select the game's executable in Settings before playing.");
            return;
        }

        // BepInEx is required to load any mods; install the official release on first launch.
        if (!_bepInExInstaller.IsInstalled(environment))
        {
            var installed = await _dialogService.GenerateBooleanLoadingProcess(
                $"Failed to install BepInEx automatically.\nCheck your internet connection and try again.\nIf this issue persists, try:\n{Constants.CommonIssuesSolution}",
                null,
                "Installing BepInEx", "Preparing BepInEx installation...",
                (Delegate)_bepInExInstaller.InstallAsync,
                environment);

            if (!installed) return;
        }

        var launchResult = _gameLaunchService.Launch(environment);
        if (launchResult.IsFailure)
        {
            await _dialogService.NotifyUser(Constants.FailDialog,
                $"Failed to launch Baldi's Basics Plus!\n{launchResult.Error}");
        }
    }

    private void GoTo<TVm>()
        where TVm : PageViewModel
    {
        if (CurrentPage is not TVm)
            CurrentPage = _pageFactory!.GetPageViewModel<TVm>();
    }

    /// <summary>
    /// Show the App Info dialog.
    /// </summary>
    private async Task RevealAboutSectionUi()
    {
        var dialog = _dialogService.GetDialog<AppInfoDialogViewModel>();
        dialog.Prepare();
        await _dialogService.ShowDialog(dialog);
    }

    /// <summary>
    /// Checks whether there's a default profile available or not. If not, one is created automatically.
    /// </summary>
    private async Task UpdateProfileRepository(bool updateProfileDataBeforeSwitch, bool forceExtract = false)
    {
        // Messages Setup
        const string firstAttemptFail =
            "The profile system failed to retrieve the new list of profiles locally! Do you want to retry (Yes/No)\nPressing \"No\" quits the application.";
        var secondAttemptFail = firstAttemptFail +
                                $"\nWhen closing the application, try following these recommendations:\n{Constants.CommonIssuesSolution}";

        // Boolean setup
        var firstAttemptDone = false;

        // Infinite loop for updating profiles
        while (true)
        {
            // If the update fails, prompt the user a question.
            if (!await _dialogService.GenerateBooleanLoadingProcess(
                    null,
                    null,
                    "Profile Repository Update", "Updating Profile Repository...",
                    (Delegate)_profileManager.UpdateProfileRepository,
                    _settingsService.CurrentSettings.CurrentProfileSet,
                    updateProfileDataBeforeSwitch,
                    forceExtract
                ))
            {
                // If the user chooses "No", close the application.
                if (!await _dialogService.PromptUserQuestion(Constants.FailDialog,
                        firstAttemptDone ? secondAttemptFail : firstAttemptFail))
                {
                    // Exit application forcefully
                    _applicationManager.Exit();
                    return;
                }

                firstAttemptDone = true;
                continue;
            }

            break;
        }
    }

    // False means no changes needed; True means user wants to overwrite profile.
    private async Task<bool> UpdateEnvironmentSnapshot(bool raiseQuestionIfDifferencesDetected)
    {
        if (_gameEnvironmentController.CurrentEnvironment == null) return false;

        // TODO: Localization here
        const string question = """
                                Conflict detected between GMP's working directory's settings and the current profile's settings. The content inside the loaded profile differs from what the current working directory has stored.

                                How would you like to proceed?
                                ADAPT: Merge the profile's data with the active mods (keep the current mods, adds any missing ones from the profile).
                                IGNORE: Ignore the working directory's settings and potentially overwrite with the profile's content.
                                """;

        // If the snapshot returns true, there's a difference to be solved.
        var (success, result) = await _dialogService.GenerateGenericLoadingProcess(
                null,
                null,
                "Updating Environment", "Checking for snapshot differences...",
                (Delegate)_gameEnvironmentController.UpdateEnvironmentSnapshot
            );

        // If the check itself failed/cancelled, do not risk overwriting profile data.
        if (!success || result is not SnapshotChangeReport report) return false;
        if (!report.HasChanges || !raiseQuestionIfDifferencesDetected) return true;

        // Show the snapshot changes in a dialog with TreeDataGrid
        var logContainer = report.ToLogContainer();
        var confirmViewModel = _dialogService.GetDialog<ConfirmDialogViewModel>();
        confirmViewModel.Prepare(false, Constants.WarningDialog, question, "Adapt", "Ignore", null, logContainer);
        await _dialogService.ShowDialog(confirmViewModel);
            
        return confirmViewModel.Confirmed; // True = Adapt, False = Ignore
    }

    #endregion

    #region Profile Manipulation

    private async Task ExportProfileMetadata(ProfileMetadata profile)
    {
        if (!await _dialogService.PromptUserQuestion(
                $"Export '{profile.Name}'?",
                $"Are you sure you want to export '{profile.Name}'?")) return;

        // Make sure the exported archive reflects the current game folder state when exporting
        // the active profile (e.g. after toggling mods).
        var activeProfile = _profileManager.ActiveProfile;
        if (activeProfile != null && _gameEnvironmentController.CurrentEnvironment != null &&
            string.Equals(activeProfile.Name, profile.Name, StringComparison.OrdinalIgnoreCase))
        {
            if (!await _dialogService.GenerateBooleanLoadingProcess(
                    $"Failed to save the active profile before exporting.\n{Constants.CommonIssuesSolution}",
                    null, "Profile Export", "Preparing profile for export...",
                    (Delegate)_profileManager.SaveActiveProfile))
                return;
        }

        if (!await _dialogService.GenerateBooleanLoadingProcess(
                failDialogDescription:
                $"Failed to export the profile! If you're still having issues, try this:\n{Constants.CommonIssuesSolution}",
                successDialogDescription: null,
                "Profile Export", "Exporting profile...", (Delegate)_profileExportController.ExportProfile, profile
            ))
            return;

        await _directoryLauncher.OpenDirectoryInfo(
            new DirectoryInfo(_gameEnvironmentController.GetOrCreateProfilesExportFolderPath()));
    }

    private async Task DeleteProfileMetadataUiAsync(ProfileMetadata profile)
    {
        // Ensure the user wants to delete the profile.
        if (!await _dialogService.PromptUserQuestion(
                $"Delete '{profile.Name}'?",
                $"Are you sure you want to delete '{profile.Name}'?"))
            return;

        // Attempts to delete the profile.
        var deleted = await _dialogService.GenerateBooleanLoadingProcess(
            $"Failed to delete the profile '{profile.Name}'.",
            $"Successfully deleted the profile '{profile.Name}'.",
            "Deleting profile...", null, (Delegate)_profileDestructor.DeleteProfile, profile
        );

        if (!deleted) return;

        // Refresh the profile list (deleting the active profile switched to a replacement).
        ApplyActiveProfileUpdate(_profileManager.ActiveProfile);
        if (_gameEnvironmentController.CurrentEnvironment != null)
            await UpdateEnvironmentSnapshot(false);
    }

    private async Task CreateProfileUiAsync()
    {
        // Create the dialog to make profiles.
        var creatingPfDialog = _dialogService.GetDialog<CreateProfileDialogViewModel>();
        creatingPfDialog.Prepare(_filePicker, ProfileMetadataCollection!.Select(p => p.Name));
        await _dialogService.ShowDialog(creatingPfDialog);

        // If not confirmed, cancel.
        if (!creatingPfDialog.Confirmed) return;

        var succeeded = false;

        // Get the index.
        switch (creatingPfDialog.SelectedTabIndex)
        {
            case 0: // Create New
            {
                succeeded = await _dialogService.GenerateBooleanLoadingProcess(
                    "Failed to create the profile!",
                    $"Created \'{creatingPfDialog.ProfileName}\' successfully!",
                    "Creating new profile...", null, (Delegate)_profileCreator.CreateProfile,
                    new ProfileMetadata { Name = creatingPfDialog.ProfileName ?? "New Profile" });
                break;
            }
            case 1: // Clone
            {
                // Get the profile name.
                var targetProfile = creatingPfDialog.ExistingProfiles[creatingPfDialog.ProfileIndexToClone ?? 0];
                // Resolve source profile instance by name if the dialog only exposes strings.
                var sourceProfile = ProfileMetadataCollection!.FirstOrDefault(p =>
                    string.Equals(p.Name, targetProfile, StringComparison.OrdinalIgnoreCase));
                
                if (sourceProfile == null) return;

                // Clone profile.
                succeeded = await _dialogService.GenerateBooleanLoadingProcess(
                    "Failed to clone the profile!",
                    $"Cloned to \'{creatingPfDialog.CloneProfileName}\' successfully!",
                    "Cloning profile...", "Selecting profile and cloning it...",
                    (Delegate)_profileCloner.CloneProfile, sourceProfile, creatingPfDialog.CloneProfileName);
                break;
            }
            case 2: // Import
            {
                if (string.IsNullOrEmpty(creatingPfDialog.ProfileImportPath)) return;

                succeeded = await _dialogService.GenerateBooleanLoadingProcess(
                    "Failed to import the profile!",
                    $"Imported \'{Path.GetFileName(creatingPfDialog.ProfileImportPath)}\' successfully!",
                    "Importing profile...", "Selecting profile and importing it...",
                    (Delegate)_profileExportController.ExtractExportedProfile, creatingPfDialog.ProfileImportPath);
                break;
            }
        }
        
        // Only refresh the repository when the profile was actually created/cloned/imported.
        if (!succeeded) return;
        await UpdateProfileRepository(false);
    }

    private async Task SwitchProfileUiAsync(ProfileMetadata profile)
    {
        if (_profileManager.ActiveProfile == profile) return;

        if (!await _dialogService.PromptUserQuestion(
                $"Switch to \'{profile.Name}\'?",
                "Are you sure you want to switch to this profile?"))
            return;

        // Loading process
        var switched = await _dialogService.GenerateBooleanLoadingProcess(
            $"Failed to switch the profile \'{profile.Name}\' due to an unknown reason.\nIf this issue persists, you can try:\n{Constants.CommonIssuesSolution}",
            $"Successfully switched to \'{profile.Name}\'.",
            null, null, (Delegate)_profileManager.SetActiveProfile, profile
        );

        if (switched && _gameEnvironmentController.CurrentEnvironment != null)
            await UpdateEnvironmentSnapshot(false);
    }

    #endregion
}
