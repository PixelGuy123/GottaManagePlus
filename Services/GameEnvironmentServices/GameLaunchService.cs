using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using GottaManagePlus.Interfaces.GameEnvironment;
using GottaManagePlus.Models;
using Serilog;

namespace GottaManagePlus.Services.GameEnvironmentServices;

/// <summary>
/// Launches the game executables for the active environment, going through BepInEx
/// (UnityDoorstop) when required.
/// </summary>
public sealed class GameLaunchService(ILogger logger, IModLoaderInstallation modLoaderInstallation) : IGameLaunchService
{
    private readonly ILogger _logger = logger;
    private readonly IModLoaderInstallation _modLoaderInstallation = modLoaderInstallation;

    /// <summary>
    /// Launches the game for the provided environment.
    /// </summary>
    /// <returns>A <see cref="Result"/> describing whether the process started.</returns>
    public Result Launch(IGameEnvironment? environment)
    {
        if (environment == null)
            return Result.Failure("No valid game environment is set.");

        try
        {
            var rootPath = Path.GetFullPath(environment.RootPath.BasePath);
            var executablePath = Path.GetFullPath(environment.ExecutablePath.BasePath);

            if (!Directory.Exists(rootPath))
                return Result.Failure($"The game folder '{rootPath}' does not exist.");

            if (OperatingSystem.IsWindows())
            {
                if (!File.Exists(executablePath))
                    return Result.Failure($"The game executable '{executablePath}' was not found.");

                var startInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    WorkingDirectory = rootPath,
                    UseShellExecute = false
                };
                Process.Start(startInfo)?.Dispose();
                _logger.Information("Launched game executable '{Executable}' (working directory '{Root}').",
                    executablePath, rootPath);
                return Result.Success();
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                var executableExists = OperatingSystem.IsMacOS()
                    ? Directory.Exists(executablePath)
                    : File.Exists(executablePath);
                if (!executableExists)
                    return Result.Failure($"The game executable '{executablePath}' was not found.");

                if (!_modLoaderInstallation.IsInstalled(environment))
                    return Result.Failure("BepInEx is not installed. Install BepInEx before launching the game.");

                var scriptPath = Path.Combine(rootPath, Constants.BepInExLauncherScriptName);
                if (!File.Exists(scriptPath))
                    return Result.Failure($"The BepInEx launcher script '{Constants.BepInExLauncherScriptName}' was not found.");

                if (!TryConfigureBepInExScript(scriptPath, Path.GetFileName(executablePath), out var scriptError))
                    return Result.Failure(scriptError!);

                var startInfo = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    WorkingDirectory = rootPath,
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(scriptPath);

                Process.Start(startInfo)?.Dispose();
                _logger.Information("Launched game through BepInEx script '{Script}' (working directory '{Root}').",
                    scriptPath, rootPath);
                return Result.Success();
            }

            return Result.Failure("Launching the game is not supported on this operating system.");
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to launch the game.");
            return Result.Failure(e.Message);
        }
    }

    /// <summary>
    /// Writes the executable name into BepInEx's launcher script and ensures it is executable.
    /// </summary>
    public bool TryConfigureBepInExScript(string scriptPath, string executableName, out string? error)
    {
        error = null;
        try
        {
            var content = File.ReadAllText(scriptPath);
            var pattern = new Regex(@"^executable_name=.*$", RegexOptions.Multiline);
            var replacement = $"executable_name=\"{executableName}\"";

            if (pattern.IsMatch(content))
                content = pattern.Replace(content, replacement, 1);
            else
                content = content.TrimEnd() + Environment.NewLine + replacement + Environment.NewLine;

            File.WriteAllText(scriptPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(scriptPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
                catch (Exception e)
                {
                    _logger.Warning(e, "Failed to mark '{Script}' as executable.", scriptPath);
                }
            }

            return true;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to configure BepInEx script '{Script}'.", scriptPath);
            error = $"Failed to configure the BepInEx launcher script: {e.Message}";
            return false;
        }
    }
}
