using System.IO.Compression;
using System.Net.Http;
using GottaManagePlus.Interfaces.GameEnvironment;
using GottaManagePlus.Models;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.GameEnvironmentServices;

/// <summary>
/// Downloads and installs the official BepInEx 5 release into a Baldi's Basics Plus
/// game environment, and reports whether it is already present.
/// </summary>
public sealed class BepInExInstaller
{
    public const string ClientName = "BepInEx";
    public const string BepInExVersion = "5.4.23.6";

    private const string ReleaseBaseUrl =
        $"https://github.com/BepInEx/BepInEx/releases/download/v{BepInExVersion}";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;

    public BepInExInstaller(IHttpClientFactory httpClientFactory, ILogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Gets the archive file name for the current operating system.
    /// </summary>
    public static string GetArchiveFileName()
    {
        if (OperatingSystem.IsWindows()) return $"BepInEx_win_x64_{BepInExVersion}.zip";
        if (OperatingSystem.IsMacOS()) return $"BepInEx_macos_universal_{BepInExVersion}.zip";
        if (OperatingSystem.IsLinux()) return $"BepInEx_linux_x64_{BepInExVersion}.zip";
        throw new PlatformNotSupportedException("BepInEx installation is not supported on this platform.");
    }

    /// <summary>
    /// Gets the download URL for the current operating system.
    /// </summary>
    public static string GetDownloadUrl() => $"{ReleaseBaseUrl}/{GetArchiveFileName()}";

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
                       File.Exists(Path.Combine(root, "run_bepinex.sh"));

            if (OperatingSystem.IsLinux())
                return File.Exists(Path.Combine(root, "libdoorstop.so")) &&
                       File.Exists(Path.Combine(root, "run_bepinex.sh"));

            return false;
        }
        catch (Exception e)
        {
            _logger.Warning(e, "Failed to verify BepInEx installation.");
            return false;
        }
    }

    /// <summary>
    /// Downloads the official BepInEx archive for the current platform and extracts it
    /// into the game's root folder. Creates the standard plugins/config/patchers folders.
    /// </summary>
    /// <returns><see langword="true"/> if BepInEx is installed after the operation; otherwise <see langword="false"/>.</returns>
    public async Task<bool> InstallAsync(
        IGameEnvironment environment,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (environment == null)
        {
            _logger.Warning("Cannot install BepInEx: no game environment was provided.");
            return false;
        }

        string? tempRoot = null;
        try
        {
            var rootPath = Path.GetFullPath(environment.RootPath.BasePath);
            if (!Directory.Exists(rootPath))
            {
                _logger.Warning("Cannot install BepInEx: game folder '{Path}' does not exist.", rootPath);
                return false;
            }

            var archiveName = GetArchiveFileName();
            var downloadUrl = GetDownloadUrl();

            tempRoot = Path.Combine(rootPath, Constants.App_RootFolder, Constants.App_TemporaryFolder,
                "bepinex_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            var archivePath = Path.Combine(tempRoot, archiveName);

            progress?.Report(new ProgressReport("Installing BepInEx",
                $"Downloading {archiveName}..."));

            var httpClient = _httpClientFactory.CreateClient(ClientName);
            using var response = await httpClient.GetAsync(downloadUrl,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Warning("Failed to download BepInEx from '{Url}': HTTP {StatusCode}",
                    downloadUrl, response.StatusCode);
                progress?.Report(new ProgressReport("Installing BepInEx",
                    $"Download failed: HTTP {(int)response.StatusCode}"));
                return false;
            }

            var contentLength = response.Content.Headers.ContentLength;
            await using (var httpStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = new FileStream(archivePath, FileMode.Create, FileAccess.Write,
                             FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await httpStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    totalRead += read;
                    if (contentLength is > 0)
                    {
                        progress?.Report(new ProgressReport(totalRead, contentLength.Value,
                            currentStatus: $"Downloading BepInEx ({archiveName})...",
                            usePercentage: true));
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new ProgressReport("Installing BepInEx", "Extracting BepInEx files..."));

            using (var archive = ZipFile.OpenRead(archivePath))
            {
                // Validate every entry before extracting anything (zip-slip protection).
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.FullName)) continue;
                    _ = ArchiveSafetyUtils.GetSafeEntryPath(rootPath, entry.FullName);
                }

                var extracted = 0;
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.FullName)) continue;

                    var destinationPath = ArchiveSafetyUtils.GetSafeEntryPath(rootPath, entry.FullName);
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destinationPath);
                        continue;
                    }

                    var destinationDirectory = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(destinationDirectory))
                        Directory.CreateDirectory(destinationDirectory);

                    entry.ExtractToFile(destinationPath, overwrite: true);
                    extracted++;
                    progress?.Report(new ProgressReport(extracted, archive.Entries.Count,
                        currentStatus: $"Extracting BepInEx files... ({extracted}/{archive.Entries.Count})"));
                }
            }

            // The release archive does not ship the user folders; create them explicitly.
            Directory.CreateDirectory(Path.Combine(rootPath, Constants.BepInExFolderName, Constants.PluginsFolder));
            Directory.CreateDirectory(Path.Combine(rootPath, Constants.BepInExFolderName, Constants.ConfigFolder));
            Directory.CreateDirectory(Path.Combine(rootPath, Constants.BepInExFolderName, Constants.PatchersFolder));

            if (!OperatingSystem.IsWindows())
            {
                var scriptPath = Path.Combine(rootPath, "run_bepinex.sh");
                if (File.Exists(scriptPath))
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
                        _logger.Warning(e, "Failed to mark run_bepinex.sh as executable.");
                    }
                }
            }

            // Also mark any bundled shared libraries as executable on Unix so the loader can use them.
            if (!OperatingSystem.IsWindows())
            {
                foreach (var library in new[] { "libdoorstop.so", "libdoorstop.dylib" })
                {
                    var libraryPath = Path.Combine(rootPath, library);
                    if (!File.Exists(libraryPath)) continue;
                    try
                    {
                        File.SetUnixFileMode(libraryPath,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    }
                    catch
                    {
                        // Best effort.
                    }
                }
            }

            if (!IsInstalled(environment))
            {
                _logger.Warning("BepInEx extraction finished but the installation could not be verified.");
                return false;
            }

            progress?.Report(new ProgressReport("Installing BepInEx", "BepInEx installed successfully."));
            _logger.Information("BepInEx {Version} installed successfully into '{Root}'.", BepInExVersion, rootPath);
            return true;
        }
        catch (OperationCanceledException)
        {
            _logger.Information("BepInEx installation was cancelled.");
            throw;
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to install BepInEx.");
            progress?.Report(new ProgressReport("Installing BepInEx", $"Installation failed: {e.Message}"));
            return false;
        }
        finally
        {
            if (tempRoot != null)
            {
                try
                {
                    if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
                }
                catch
                {
                    // Best effort cleanup of the temporary download directory.
                }
            }
        }
    }
}
