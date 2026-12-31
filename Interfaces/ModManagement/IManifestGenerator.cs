using GottaManagePlus.Models.ModManagement;

namespace GottaManagePlus.Interfaces.ModManagement;

public interface IManifestGenerator
{
    Task<ModManifest?> GenerateAsync(string modRootPath, CancellationToken cancellationToken = default);
}
