using GottaManagePlus.Interfaces.GameEnvironment;
using Serilog;

namespace GottaManagePlus.Services.GameEnvironmentServices;

/// <summary>
/// Checks whether the BepInEx mod loader is installed in a game environment.
/// </summary>
public sealed class ModLoaderInstallation(ILogger logger) : IModLoaderInstallation
{
    private readonly ILogger _logger = logger;

    /// <summary>
    /// Checks whether BepInEx appears to be installed in the environment's game folder.
    /// </summary>
    public bool IsInstalled(IGameEnvironment? environment)
    {
        if (environment == null) return false;

        try
        {
            var root = Path.GetFullPath(environment.RootPath.BasePath);
            var core = Path.Combine(root, Constants.BepInExFolderName, "core");
            if (!Directory.Exists(core)) return false;
            if (!File.Exists(Path.Combine(core, "BepInEx.Preloader.dll"))) return false;

            if (OperatingSystem.IsWindows())
                return File.Exists(Path.Combine(root, "winhttp.dll"));

            if (OperatingSystem.IsMacOS())
                return File.Exists(Path.Combine(root, "libdoorstop.dylib")) &&
                       File.Exists(Path.Combine(root, Constants.BepInExLauncherScriptName));

            if (OperatingSystem.IsLinux())
                return File.Exists(Path.Combine(root, "libdoorstop.so")) &&
                       File.Exists(Path.Combine(root, Constants.BepInExLauncherScriptName));

            return false;
        }
        catch (Exception e)
        {
            _logger.Warning(e, "Failed to verify BepInEx installation.");
            return false;
        }
    }
}
