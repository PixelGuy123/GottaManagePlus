using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;

namespace GottaManagePlus.Interfaces.ProfileManagement;

public interface IProfileExportController
{
    bool ExportProfile(ProfileMetadata profile);
    ProfileMetadata? ReadExportedProfile(string path);
    bool ExtractExportedProfile(string path);
}
