using GottaManagePlus.Interfaces.ProfileManagement;
using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Services.ProfileServices.Writers;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.ProfileServices.Management;

public class LocalProfileCloner(
    ProfileRepository repository,
    GameEnvironmentController controller,
    ILogger logger
) : IProfileCloner
{
    // ---- Private ----
    private readonly ProfileRepository _repository = repository;
    private readonly GameEnvironmentController _controller = controller;
    private readonly ILogger _logger = logger;

    // ---- Public ----
    public ProfileMetadata? CloneProfile(ProfileMetadata metadata, string newName)
    {
        if (!ProfileNameUtils.IsValidName(newName) || _repository.TryGet(newName, out _))
        {
            _logger.Warning("Cannot clone profile to invalid or existing name '{Name}'.", newName);
            return null;
        }

        // Get Profiles' folder.
        var profilesFolder = _controller.GetOrCreateProfilesFolderPath();

        // Get the metadata inside the storage.
        var metadataPath = metadata.GetPhysicalPath(_controller);
        if (!Directory.Exists(metadataPath))
        {
            _logger.Warning("Source profile directory does not exist: '{Path}'.", metadataPath);
            return null;
        }

        var newProfileDirPath = _controller.SearchAbsolutePath(profilesFolder, newName);
        if (Directory.Exists(newProfileDirPath))
        {
            _logger.Warning("Destination profile directory already exists: '{Path}'.", newProfileDirPath);
            return null;
        }

        // Get a copy of the metadata.
        var newMetadata = new ProfileMetadata(metadata, false)
        {
            Name = newName
        };

        DirectoryInfo? newProfileDir = null;
        try
        {
            // Copy the whole profile directory preserving its structure.
            newProfileDir = Directory.CreateDirectory(newProfileDirPath);
            foreach (var file in Directory.EnumerateFiles(metadataPath, "*", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(metadataPath, file);
                var destinationFile = Path.Combine(newProfileDir.FullName, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
                File.Copy(file, destinationFile, true);
            }

            // Locate the compacted file and rename it.
            var oldZipPath = Path.Combine(newProfileDir.FullName, metadata.Name + Constants.ProfileDefaultExtension);
            var newZipPath = Path.Combine(newProfileDir.FullName, newName + Constants.ProfileDefaultExtension);
            if (!string.Equals(oldZipPath, newZipPath, StringComparison.OrdinalIgnoreCase) && File.Exists(oldZipPath))
                File.Move(oldZipPath, newZipPath, overwrite: true);

            // Write the metadata to the new directory.
            File.WriteAllText(
                Path.Combine(newProfileDir.FullName, Constants.ProfileMetadataFileName),
                newMetadata.Serialize());

            // Registers the new metadata last so a failed copy does not leave a broken entry.
            if (!_repository.Add(newMetadata))
            {
                TryDeleteDirectory(newProfileDir);
                return null;
            }

            return newMetadata;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to clone profile '{Source}' to '{Name}'.", metadata.Name, newName);
            TryDeleteDirectory(newProfileDir);
            return null;
        }
    }

    private void TryDeleteDirectory(DirectoryInfo? directory)
    {
        try
        {
            if (directory is { Exists: true })
                directory.Delete(true);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "Failed to clean up cloned profile directory '{Path}'.", directory?.FullName);
        }
    }
}
