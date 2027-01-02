using GottaManagePlus.Models;

namespace GottaManagePlus.Interfaces.GameEnvironment;

public interface IGameLaunchService
{
    Result Launch(IGameEnvironment? environment);
    bool TryConfigureBepInExScript(string scriptPath, string executableName, out string? error);
}
