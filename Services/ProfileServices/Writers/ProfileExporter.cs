using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;
using SharpCompress.Common;
using SharpCompress.Writers;

namespace GottaManagePlus.Services.ProfileServices.Writers;

/// <summary>
/// A <c>.gmpProfile</c> generator for the profiles.
/// </summary>
public sealed class ProfileExporter(ILogger logger)
{
    public const ArchiveType ArchiveType = SharpCompress.Common.ArchiveType.Zip;
    
    // ----- Private -----
    private readonly ILogger _logger = logger;
    
    // ----- Public -----
    /// <summary>
    /// Exports a profile in the <c>.gmpProfile</c> format.
    /// </summary>
    /// <param name="exportPath">The directory to export the profile to.</param>
    /// <param name="profile">The <see cref="ProfileMetadata"/> to be exported.</param>
    /// <param name="controller">The controller to safely search the desired export path.</param>
    /// <returns><see langword="true"/> if the profile was exported; otherwise <see langword="false"/>.</returns>
    public bool ExportProfileTo(string exportPath, ProfileMetadata profile, GameEnvironmentController controller)
    {
        var targetFile = Path.Combine(exportPath, $"{profile.Name}{Constants.ExportedProfileExtension}");
        var tempFile = targetFile + ".tmp";
        try
        {
            // Get the path of the profile.
            var physicalPath = profile.GetPhysicalPath(controller);

            // Get the profile's directory.
            var profileDir = new DirectoryInfo(physicalPath);
            if (!profileDir.Exists) throw new IOException("Profile directory does not exist.");

            Directory.CreateDirectory(exportPath);
            if (File.Exists(tempFile)) File.Delete(tempFile);

            // If the profile's directory exists, then zip it up in a custom extension.
            // Truncate (FileMode.Create) so re-exporting never leaves stale bytes behind.
            using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                // Make the writer, then write the content to it.
                using var writer = WriterFactory.OpenWriter(fileStream, ArchiveType, WriterOptions.ForZip());

                _logger.Information("Exporting profile to '{dir}'...", profileDir.FullName);
                foreach (var file in Directory.EnumerateFiles(profileDir.FullName, "*", SearchOption.AllDirectories))
                {
                    var key = Path.GetRelativePath(profileDir.FullName, file)
                        .Replace('\\', '/')
                        .TrimStart('/');
                    writer.Write(key, file);
                }
                _logger.Information("Successfully exported profile to '{dir}'", profileDir.FullName);
            }

            File.Move(tempFile, targetFile, overwrite: true);
            return true;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to export profile '{profName}' to '{path}'.", profile.Name, exportPath);
            try
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
            catch
            {
                // suppress cleanup failure
            }
            return false;
        }
    }
}
