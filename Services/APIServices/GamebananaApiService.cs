using System.Text.Json;
using Avalonia.Logging;
using Avalonia.Media.Imaging;
using ByteSizeLib;
using GottaManagePlus.Models;
using GottaManagePlus.Models.UI;
using GottaManagePlus.Services.GameEnvironmentServices;
using GottaManagePlus.Utils;
using Serilog;

namespace GottaManagePlus.Services.APIServices;

public class GamebananaApiService(IHttpClientFactory httpClientFactory)
{
    private const string
        ClientName = "GameBanana",
        apiVersion = "apiv12"; // Current API Version
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private const int defaultStreamAllocationBuffer = 81920;

    // ----- Public ------
    /// <summary>
    /// Attempts to retrieve the Gamebanana submission data.
    /// </summary>
    /// <param name="id">The id of the submission.</param>
    /// <param name="cancellationToken">Token to cancel this request.</param>
    /// <returns>A <see cref="Result{T}"/> containing the <see cref="ModItem"/> if successful, or an error message if failed.</returns>
    public async Task<Result<ModItem>> GetSubmissionDataAsync(int id, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _httpClientFactory.CreateClient(ClientName)
                .GetAsync($"{apiVersion}/Mod/{id}/ProfilePage", cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return Result<ModItem>.Success(
                    ModItem.FromJson(
                        JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken))));
            }

            Log.Logger.Error("Failed to retrieve the data from Mod/{id}", id);
            return Result<ModItem>.Failure($"API Error: {response.StatusCode}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Unexpected error retrieving submission {id}.", id);
            return Result<ModItem>.Failure($"Unexpected error: {ex.Message}");
        }
    }
    
    /// <summary>
    /// Attempts to search through Gamebanana API.
    /// </summary>
    /// <param name="page">The page to follow up.</param>
    /// <param name="searchTerm">The term to be used for filtering the search.</param>
    /// <param name="cancellationToken">Token to cancel this request.</param>
    /// <returns>A <see cref="GameBananaIndex"/> with the data from the request.</returns>
    /// <exception cref="HttpRequestException">Thrown if the request fails.</exception>
    public async Task<Result<GameBananaIndex>> GetSubmissionListAsync(int page, string? searchTerm = null, CancellationToken cancellationToken = default)
    {
        try
        {
            // Try to request to GB.
            var encodedTerm = string.IsNullOrWhiteSpace(searchTerm)
                ? null
                : Uri.EscapeDataString(searchTerm.Trim());
            var urlToUse = encodedTerm == null
                ? $"/Mod/Index?_nPerpage=15&_aFilters[Generic_Category]=4609&_nPage={page}"
                : $"/Mod/Index?_nPerpage=15&_aFilters[Generic_Category]=4609&_aFilters[Generic_Name]=contains,{encodedTerm}&_nPage={page}";
            // URL: https://gamebanana.com/apiv12/Mod/Index?_nPerpage=15&_aFilters[Generic_Category]=4609&_nPage={page}&_aFilters[Generic_Name]=contains,{searchTerm}
            var response = await _httpClientFactory.CreateClient(ClientName)
                .GetAsync($"{apiVersion}{urlToUse}", cancellationToken);

            // If successful, get the document.
            if (response.IsSuccessStatusCode)
                return Result<GameBananaIndex>.Success(
                    GameBananaIndex.FromJson(
                        JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken))));

            // Otherwise, return failure.
            Log.Logger.Error("Failed to retrieve the data from list ({page}).", page);
            return Result<GameBananaIndex>.Failure($"API Error: {response.StatusCode}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Unexpected error retrieving submission list (page {page}).", page);
            return Result<GameBananaIndex>.Failure($"Unexpected error: {ex.Message}");
        }
    }

    /// <summary>
    /// Attempts to get an <see cref="IndexedFile"/> instance from a determined id.
    /// </summary>
    /// <param name="id">The id of the file.</param>
    /// <param name="cancellationToken">Token to cancel this request.</param>
    /// <returns>A <see cref="Result{T}"/> containing the <see cref="IndexedFile"/> if successful, or an error message if failed.</returns>
    public async Task<Result<IndexedFile>> GetIndexedFileFromFileId(int id, CancellationToken cancellationToken = default)
    {
        try
        {
            // Try to request to GB.
            // URL: https://gamebanana.com/apiv12/File/{id}
            var response = await _httpClientFactory.CreateClient(ClientName)
                .GetAsync($"{apiVersion}/File/{id}", cancellationToken);

            // If successful, get the document.
            if (response.IsSuccessStatusCode)
                return Result<IndexedFile>.Success(
                    IndexedFile.CreateOrGetIndexedFile(
                        JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken))));

            // Otherwise, return failure.
            Log.Logger.Error("Failed to retrieve the data from file id ({id}).", id);
            return Result<IndexedFile>.Failure($"API Error: {response.StatusCode}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Unexpected error retrieving file metadata ({id}).", id);
            return Result<IndexedFile>.Failure($"Unexpected error: {ex.Message}");
        }
    }

    /// <summary>
    /// Downloads a file from the specified URL to a temporary directory and returns a <see cref="FileStream"/> for reading the downloaded content.
    /// </summary>
    /// <param name="file">The mod file containing download metadata, including <see cref="ModItem.ModFile.DownloadUrl"/> and <see cref="ModItem.ModFile.FileName"/>.</param>
    /// <param name="fileDestinationPath">The intended final destination path for the file (DIRECTORY-ONLY).</param>
    /// <param name="controller">The game environment controller used to create a temporary download directory.</param>
    /// <param name="progress">Optional progress reporter that receives download progress updates when content length is available.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous download operation.</param>
    /// <param name="logger">Optional logger for error reporting.</param>
    /// <returns>
    /// A <see cref="Result"/> containing a path (<see langword="string"/>) of the downloaded file. 
    /// or a failure result with an error message if the download fails.
    /// </returns>
    /// <remarks>
    /// The returned <see cref="FileStream"/> is opened for reading and must be disposed by the caller.
    /// The temporary directory will be cleaned up when the stream is disposed and the temp directory handle is released.
    /// </remarks>
    public async Task<Result<string>> DownloadFile(ModItem.ModFile file, string fileDestinationPath, GameEnvironmentController controller, IProgress<ProgressReport>? progress = null,
        ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Directory.Exists(fileDestinationPath))
                return Result<string>.Failure("Destination path is not an existing directory.");

            // Sanitize the file name so a malicious API response cannot traverse directories.
            var rawFileName = file.FileName ?? string.Empty;
            var safeFileName = Path.GetFileName(rawFileName);
            if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName is "." or ".." ||
                !string.Equals(safeFileName, rawFileName, StringComparison.Ordinal) ||
                safeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return Result<string>.Failure($"The server returned an invalid file name ('{rawFileName}').");
            }

            if (string.IsNullOrWhiteSpace(file.DownloadUrl))
                return Result<string>.Failure("The file does not provide a download URL.");

            // HTTP Request
            var httpClient = _httpClientFactory.CreateClient(ClientName);

            progress?.Report(new ProgressReport($"Sending request to '{file.DownloadUrl}'"));
            using var response = await httpClient.GetAsync(
                file.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            
            if (!response.IsSuccessStatusCode)
            {
                var error = $"HTTP Error: {response.StatusCode}";
                progress?.Report(new ProgressReport(error));
                return Result<string>.Failure(error);
            }
        
            // Prepare Temporary Download Location
            using var tempDir = controller.CreateTempSubdirectory(logger);
        
            // Create file for writing
            var tempFilePath = Path.Combine(tempDir.DirectoryInfo.FullName, safeFileName);
            var destinationPath = Path.Combine(fileDestinationPath, safeFileName);
        
            logger?.Information("Initialized download of file ({file})", file.ToString());

        
            // Download file to temp folder
            await using (var fileStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write,
                             FileShare.None, defaultStreamAllocationBuffer, useAsync: true))
            {
                // Download with Progress Reporting
                var contentLength = response.Content.Headers.ContentLength;
                ByteSize? userContentLength = 
                    contentLength.HasValue ? ByteSize.FromBytes(contentLength.Value) : null;
                await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);

                var buffer = new byte[defaultStreamAllocationBuffer];
                var totalBytesRead = 0L;

                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    totalBytesRead += bytesRead;

                    // Report progress if provider is set and content length is known
                    if (progress == null || !contentLength.HasValue) continue;
                    var userTotalBytesRead = ByteSize.FromBytes(totalBytesRead);
                   
                    progress.Report(
                        new ProgressReport(totalBytesRead, contentLength.Value,
                            currentStatus: $"({userTotalBytesRead}/{userContentLength}) Downloading '{file.FileName}'", usePercentage: true));
                }
            }
            
            // Move the written file to the right destination.
            File.Move(tempFilePath, destinationPath, overwrite: true);
            logger?.Information("Downloaded file to '{path}'", destinationPath);
            progress?.Report(new ProgressReport($"Downloaded file successfully to '{destinationPath}'"));
            
            return Result<string>.Success(destinationPath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            // Error Handling
            logger?.Error(e, "Failed to download file ('{file}')", file.FileName);
            var error = $"Download Failure: {e.Message}";
            progress?.Report(new ProgressReport(error));
            return Result<string>.Failure(error);
        }
    }

    /// <summary>
    /// Attempts to retrieve an image from Gamebanana.
    /// </summary>
    /// <param name="uri">The URL for the image (absolute or relative).</param>
    /// <param name="progress">For reporting download progress.</param>
    /// <param name="cancellationToken">For cancelling the bitmap load.</param>
    /// <returns>A <see cref="Result{T}"/> containing the <see cref="Bitmap"/> if successful, or an error message if failed.</returns>
    public async Task<Result<Bitmap>> GetImageAsync(
        string uri,
        IProgress<ProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var httpClient = _httpClientFactory.CreateClient(ClientName);
            using var response = await httpClient.GetAsync(
                uri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
                return Result<Bitmap>.Failure($"HTTP Error: {response.StatusCode}");


            var contentLength = response.Content.Headers.ContentLength;
            await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);

            var buffer = new byte[defaultStreamAllocationBuffer];
            var totalBytesRead = 0L;
            using var memoryStream = new MemoryStream();

            int bytesRead;
            while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await memoryStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                totalBytesRead += bytesRead;

                // Report progress if provider is set and content length is known
                if (progress == null || !contentLength.HasValue) continue;
                progress.Report(
                    new ProgressReport(totalBytesRead, contentLength.Value,
                        currentStatus: "Retrieving image from URL...", usePercentage: true));
            }

            // For reading the stream, it needs to have its position reset
            memoryStream.Position = 0;

            return Result<Bitmap>.Success(new Bitmap(memoryStream));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Logger.Error(e, "Failed to retrieve image from URL: '{url}'.", uri);
            return Result<Bitmap>.Failure($"Failed to retrieve image from URL: '{uri}'");
        }
    }
}