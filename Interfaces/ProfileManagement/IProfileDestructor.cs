using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;

namespace GottaManagePlus.Interfaces.ProfileManagement;

public interface IProfileDestructor
{
    /// <summary>
    /// Deletes a profile from the repository and from disk.
    /// </summary>
    /// <returns><see langword="true"/> if the profile was deleted; otherwise <see langword="false"/>.</returns>
    Task<bool> DeleteProfile(ProfileMetadata metadata, IProgress<ProgressReport>? progress);
}
