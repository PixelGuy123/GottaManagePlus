using GottaManagePlus.Models;

namespace GottaManagePlus.Interfaces.GameEnvironment;

public interface IBepInExInstaller
{
    Task<bool> InstallAsync(
        IGameEnvironment environment,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default);
}
