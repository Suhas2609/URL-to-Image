using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.ImageProcessing;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Retrieval;

public enum DriveTargetKind
{
    File,
    Folder
}

public readonly record struct DriveTarget(
    DriveTargetKind Kind,
    string Id,
    string? ResourceKey
);

public sealed record DriveFolderItemResult(
    int DiscoveredCountInPage,
    RetrievedImage? Image,
    IngestionItemOutcome? Failure,
    IngestionItemOutcome? Skipped
);

public sealed record DriveIngressOutcome(
    IReadOnlyList<IngressStreamItem> Workbooks,
    IReadOnlyList<IngressStreamItem> Images,
    IReadOnlyList<string> Warnings
);

/// <summary>
/// Retrieves publicly shared ("Anyone with the link") Google Drive files and folders
/// using the official Google Drive API v3 authenticated with a backend-only API key.
/// Completely independent of <see cref="DirectImageRetriever"/> and <see cref="HtmlImageRetriever"/>.
/// </summary>
public sealed partial class GoogleDriveApiRetriever
{
    public const string HttpClientName = "GoogleDriveApiClient";
    private const string StrategyName = "GoogleDrive";
    private const string DriveHost = "drive.google.com";
    private const string DriveUserContentHost = "drive.usercontent.google.com";
    private const string DocsHost = "docs.google.com";
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private const string GoogleSpreadsheetMimeType = "application/vnd.google-apps.spreadsheet";
    private const string XlsxMimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string LegacyXlsMimeType = "application/vnd.ms-excel";
    private const string CsvMimeType = "text/csv";
    private const string GoogleAppsMimePrefix = "application/vnd.google-apps.";
    private const int ClassificationPrefixBytes = 1024;

    private static readonly HashSet<string> SupportedImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/jpg",
        "image/png",
        "image/webp"
    };

    private static readonly HashSet<string> UnsupportedImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/gif",
        "image/bmp",
        "image/tiff",
        "image/x-icon",
        "image/vnd.microsoft.icon",
        "image/avif",
        "image/heic",
        "image/heif"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GoogleDriveOptions _options;
    private readonly ILogger<GoogleDriveApiRetriever> _logger;

    public GoogleDriveApiRetriever(
        IHttpClientFactory httpClientFactory,
        IOptions<GoogleDriveOptions> options,
        ILogger<GoogleDriveApiRetriever> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public bool CanHandle(Uri? uri) => TryClassifyUrl(uri, out _, out _);

    public bool TryClassifyUrl(Uri? uri, out DriveTarget target) =>
        TryClassifyUrl(uri, out target, out _);

    public static bool IsGoogleDriveHost(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        string host = uri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
        return host is DriveHost or DriveUserContentHost or DocsHost;
    }

    public DriveTarget ParseAndValidateTarget(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!TryClassifyUrl(uri, out DriveTarget target, out ImageIngestionException? error))
        {
            throw error ?? ImageIngestionException.InvalidUrl("Unsupported Google Drive URL format.");
        }

        return target;
    }

    public async Task<RetrievedImage> RetrieveFileAsync(
        Uri source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureApiKeyConfigured();

        DriveTarget target = ParseAndValidateTarget(source);
        if (target.Kind == DriveTargetKind.Folder)
        {
            throw ImageIngestionException.UnsupportedSource(
                "A Google Drive folder URL cannot be used where a single image is required.");
        }

        DriveFileMetadata metadata = await GetFileMetadataAsync(target.Id, target.ResourceKey, cancellationToken);
        if (string.Equals(metadata.MimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase))
        {
            throw ImageIngestionException.UnsupportedSource(
                "The Google Drive URL points to a folder rather than an individual image file.");
        }

        ValidateFileMetadataForImageDownload(metadata);

        return await DownloadFileMediaAsync(
            source,
            metadata,
            target.ResourceKey,
            _options.MaxIndividualImageBytes,
            cancellationToken);
    }

    public async IAsyncEnumerable<DriveFolderItemResult> RetrieveFolderAsync(
        Uri source,
        Func<int> getRemainingBudget,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(getRemainingBudget);
        EnsureApiKeyConfigured();

        DriveTarget target = ParseAndValidateTarget(source);
        if (target.Kind != DriveTargetKind.Folder)
        {
            throw ImageIngestionException.InvalidUrl("The provided URL is not a Google Drive folder URL.");
        }

        long totalBytesDownloaded = 0;
        int folderDownloadedCount = 0;
        bool hasListedAnyFiles = false;
        int totalSupportedDiscovered = 0;
        string? pageToken = null;

        do
        {
            DriveFileListResponse page = await ListFolderPageAsync(
                target.Id,
                target.ResourceKey,
                pageToken,
                cancellationToken);

            IReadOnlyList<DriveFileMetadata> files = page.Files ?? [];
            if (files.Count > 0)
            {
                hasListedAnyFiles = true;
            }

            foreach (DriveFileMetadata file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(file.Id) ||
                    file.Trashed == true ||
                    string.Equals(file.MimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Filter to supported image types only (JPEG, PNG, WebP)
                if (!IsFolderCandidateImage(file))
                {
                    continue;
                }

                totalSupportedDiscovered++;
                string fileDisplayUrl = $"https://{DriveHost}/file/d/{file.Id}/view";

                if (getRemainingBudget() <= 0 || folderDownloadedCount >= _options.MaxFolderImages)
                {
                    yield return new DriveFolderItemResult(
                        DiscoveredCountInPage: 1,
                        Image: null,
                        Failure: null,
                        Skipped: new IngestionItemOutcome(
                            SourceUrl: fileDisplayUrl,
                            OriginalFileName: file.Name,
                            ErrorCode: ErrorCodes.ImageLimitReached,
                            ErrorMessage: $"Skipped '{file.Name ?? file.Id}' because the per-request image limit was reached.",
                            SkippedDueToLimit: true));
                    continue;
                }

                RetrievedImage? downloaded = null;
                IngestionItemOutcome? failure = null;

                try
                {
                    ValidateFileMetadataForImageDownload(file);

                    long remainingFolderBytes = _options.MaxTotalFolderDownloadBytes - totalBytesDownloaded;
                    if (remainingFolderBytes <= 0)
                    {
                        throw ImageIngestionException.ImageTooLarge(_options.MaxTotalFolderDownloadBytes);
                    }

                    long maxAllowedForThisFile = Math.Min(_options.MaxIndividualImageBytes, remainingFolderBytes);
                    downloaded = await DownloadFileMediaAsync(
                        source,
                        file,
                        target.ResourceKey,
                        maxAllowedForThisFile,
                        cancellationToken);

                    totalBytesDownloaded += downloaded.FileSize;
                    folderDownloadedCount++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    downloaded?.Dispose();
                    throw;
                }
                catch (ImageIngestionException ex)
                {
                    downloaded?.Dispose();
                    downloaded = null;
                    _logger.LogInformation(
                        "Skipping Google Drive folder file {FileId} ({FileName}) due to [{Code}]: {Message}",
                        file.Id,
                        file.Name,
                        ex.Code,
                        ex.Message);

                    failure = new IngestionItemOutcome(
                        SourceUrl: fileDisplayUrl,
                        OriginalFileName: file.Name,
                        ErrorCode: ex.Code,
                        ErrorMessage: ex.Message,
                        SkippedDueToLimit: false);
                }

                yield return new DriveFolderItemResult(
                    DiscoveredCountInPage: 1,
                    Image: downloaded,
                    Failure: failure,
                    Skipped: null);
            }

            pageToken = page.NextPageToken;
        }
        while (!string.IsNullOrWhiteSpace(pageToken));

        if (totalSupportedDiscovered == 0)
        {
            string message = hasListedAnyFiles
                ? "No supported image files (JPEG, PNG, WebP) were found in the Google Drive folder."
                : "The Google Drive folder is empty or contains no accessible image files.";
            throw ImageIngestionException.NoImageFound(message);
        }
    }

    public async Task<DriveIngressOutcome> RetrieveIngressTargetAsync(
        Uri source,
        long maxFileBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureApiKeyConfigured();

        DriveTarget target = ParseAndValidateTarget(source);
        var workbooks = new List<IngressStreamItem>();
        var images = new List<IngressStreamItem>();
        var warnings = new List<string>();

        try
        {
            if (target.Kind == DriveTargetKind.Folder)
            {
                await RetrieveIngressFolderAsync(
                    source,
                    target.Id,
                    target.ResourceKey,
                    maxFileBytes,
                    workbooks,
                    images,
                    warnings,
                    cancellationToken);
                return new DriveIngressOutcome(workbooks, images, warnings);
            }

            DriveFileMetadata metadata = await GetFileMetadataAsync(target.Id, target.ResourceKey, cancellationToken);
            if (metadata.Trashed == true)
            {
                throw ImageIngestionException.HttpNotFound();
            }

            string mime = metadata.MimeType?.Trim() ?? string.Empty;
            string ext = Path.GetExtension(metadata.Name ?? string.Empty).ToLowerInvariant();

            if (string.Equals(mime, FolderMimeType, StringComparison.OrdinalIgnoreCase))
            {
                await RetrieveIngressFolderAsync(
                    source,
                    target.Id,
                    target.ResourceKey,
                    maxFileBytes,
                    workbooks,
                    images,
                    warnings,
                    cancellationToken);
                return new DriveIngressOutcome(workbooks, images, warnings);
            }

            if (IsRejectedSpreadsheetFormat(mime, ext))
            {
                throw new ValidationException(
                    $"CSV (.csv) and legacy Excel (.xls) files are not supported ('{metadata.Name ?? target.Id}'). Please provide a .xlsx file, Google Sheet, or supported image.");
            }

            if (string.Equals(mime, GoogleSpreadsheetMimeType, StringComparison.OrdinalIgnoreCase))
            {
                workbooks.Add(await ExportGoogleSpreadsheetAsync(
                    metadata,
                    target.ResourceKey,
                    "GoogleDriveSheet",
                    source.AbsoluteUri,
                    maxFileBytes,
                    cancellationToken));
                return new DriveIngressOutcome(workbooks, images, warnings);
            }

            if (IsXlsxFile(mime, ext))
            {
                workbooks.Add(await DownloadXlsxMediaAsync(
                    metadata,
                    target.ResourceKey,
                    "GoogleDriveFile",
                    source.AbsoluteUri,
                    maxFileBytes,
                    cancellationToken));
                return new DriveIngressOutcome(workbooks, images, warnings);
            }

            if (IsFolderCandidateImage(metadata))
            {
                ValidateFileMetadataForImageDownload(metadata);
                using RetrievedImage img = await DownloadFileMediaAsync(
                    source,
                    metadata,
                    target.ResourceKey,
                    Math.Min(maxFileBytes, _options.MaxIndividualImageBytes),
                    cancellationToken);

                var copy = new MemoryStream();
                await img.Content.CopyToAsync(copy, cancellationToken);
                copy.Position = 0;

                images.Add(new IngressStreamItem(
                    FileName: metadata.Name ?? $"{target.Id}{GetExtensionForContentType(img.ContentType)}",
                    ContentType: img.ContentType ?? "image/jpeg",
                    FileSize: copy.Length,
                    SourceKind: "GoogleDriveFile",
                    SourceReference: source.AbsoluteUri,
                    Content: copy));

                return new DriveIngressOutcome(workbooks, images, warnings);
            }

            throw ImageIngestionException.UnsupportedSource(
                $"The Google Drive file '{metadata.Name ?? target.Id}' ({mime}) is not a supported .xlsx workbook, Google Sheet, or image.");
        }
        catch
        {
            foreach (var item in workbooks) await item.DisposeAsync();
            foreach (var item in images) await item.DisposeAsync();
            throw;
        }
    }

    private async Task RetrieveIngressFolderAsync(
        Uri source,
        string folderId,
        string? resourceKey,
        long maxFileBytes,
        List<IngressStreamItem> workbooks,
        List<IngressStreamItem> images,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        string? pageToken = null;

        do
        {
            DriveFileListResponse page = await ListFolderPageAsync(
                folderId,
                resourceKey,
                pageToken,
                cancellationToken);

            foreach (DriveFileMetadata file in page.Files ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(file.Id) || file.Trashed == true)
                {
                    continue;
                }

                string mime = file.MimeType?.Trim() ?? string.Empty;
                string name = string.IsNullOrWhiteSpace(file.Name) ? file.Id : file.Name.Trim();
                string ext = Path.GetExtension(name).ToLowerInvariant();
                string itemUrl = $"https://{DriveHost}/file/d/{file.Id}/view";

                if (string.Equals(mime, FolderMimeType, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"Skipped nested folder '{name}' (nested folder traversal is not supported).");
                    continue;
                }

                if (IsRejectedSpreadsheetFormat(mime, ext))
                {
                    warnings.Add($"Skipped unsupported file '{name}' (.csv and .xls files are excluded).");
                    continue;
                }

                try
                {
                    if (string.Equals(mime, GoogleSpreadsheetMimeType, StringComparison.OrdinalIgnoreCase))
                    {
                        workbooks.Add(await ExportGoogleSpreadsheetAsync(
                            file,
                            resourceKey,
                            "GoogleDriveFolder",
                            itemUrl,
                            maxFileBytes,
                            cancellationToken));
                    }
                    else if (IsXlsxFile(mime, ext))
                    {
                        workbooks.Add(await DownloadXlsxMediaAsync(
                            file,
                            resourceKey,
                            "GoogleDriveFolder",
                            itemUrl,
                            maxFileBytes,
                            cancellationToken));
                    }
                    else if (IsFolderCandidateImage(file))
                    {
                        ValidateFileMetadataForImageDownload(file);
                        using RetrievedImage img = await DownloadFileMediaAsync(
                            source,
                            file,
                            resourceKey,
                            Math.Min(maxFileBytes, _options.MaxIndividualImageBytes),
                            cancellationToken);

                        var copy = new MemoryStream();
                        await img.Content.CopyToAsync(copy, cancellationToken);
                        copy.Position = 0;

                        images.Add(new IngressStreamItem(
                            FileName: name,
                            ContentType: img.ContentType ?? "image/jpeg",
                            FileSize: copy.Length,
                            SourceKind: "GoogleDriveFolder",
                            SourceReference: itemUrl,
                            Content: copy));
                    }
                    else
                    {
                        warnings.Add($"Skipped unsupported file '{name}' ({mime}).");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is ImageIngestionException or ValidationException)
                {
                    warnings.Add($"Skipped '{name}': {ex.Message}");
                }
            }

            pageToken = page.NextPageToken;
        }
        while (!string.IsNullOrWhiteSpace(pageToken));
    }

    private async Task<IngressStreamItem> ExportGoogleSpreadsheetAsync(
        DriveFileMetadata metadata,
        string? resourceKey,
        string sourceKind,
        string sourceReference,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        string fileId = metadata.Id!;
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        string requestUrl = QueryHelpers.AddQueryString(
            $"{baseUrl}/files/{Uri.EscapeDataString(fileId)}/export",
            new Dictionary<string, string?>
            {
                ["mimeType"] = XlsxMimeType,
                ["supportsAllDrives"] = "true"
            });

        using HttpResponseMessage response = await SendDriveApiRequestAsync(
            requestUrl,
            fileId,
            resourceKey,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        await EnsureDriveSuccessAsync(response, cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        MemoryStream buffer = await ReadBoundedRawStreamAsync(
            response.Content,
            maxFileBytes,
            timeoutCts.Token,
            cancellationToken);

        if (!HasZipOoxmlSignature(buffer))
        {
            await buffer.DisposeAsync();
            throw ImageIngestionException.UnsupportedContentType(
                $"Google Drive export for '{metadata.Name ?? fileId}' did not return a valid .xlsx file.");
        }

        string fileName = EnsureXlsxExtension(metadata.Name ?? fileId);
        return new IngressStreamItem(
            FileName: fileName,
            ContentType: XlsxMimeType,
            FileSize: buffer.Length,
            SourceKind: sourceKind,
            SourceReference: sourceReference,
            Content: buffer);
    }

    private async Task<IngressStreamItem> DownloadXlsxMediaAsync(
        DriveFileMetadata metadata,
        string? resourceKey,
        string sourceKind,
        string sourceReference,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        if (metadata.Capabilities?.CanDownload == false)
        {
            throw new ImageIngestionException(
                ErrorCodes.HttpForbidden,
                "The owner has disabled downloading for this Google Drive file.",
                isTransient: false,
                upstreamStatusCode: 403);
        }

        if (long.TryParse(metadata.Size, out long declaredSize) && declaredSize > maxFileBytes)
        {
            throw ImageIngestionException.ImageTooLarge(maxFileBytes);
        }

        string fileId = metadata.Id!;
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        string requestUrl = QueryHelpers.AddQueryString(
            $"{baseUrl}/files/{Uri.EscapeDataString(fileId)}",
            new Dictionary<string, string?>
            {
                ["alt"] = "media",
                ["supportsAllDrives"] = "true"
            });

        using HttpResponseMessage response = await SendDriveApiRequestAsync(
            requestUrl,
            fileId,
            resourceKey,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        await EnsureDriveSuccessAsync(response, cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        MemoryStream buffer = await ReadBoundedRawStreamAsync(
            response.Content,
            maxFileBytes,
            timeoutCts.Token,
            cancellationToken);

        if (!HasZipOoxmlSignature(buffer))
        {
            await buffer.DisposeAsync();
            throw ImageIngestionException.UnsupportedContentType(
                $"Google Drive file '{metadata.Name ?? fileId}' is not a valid .xlsx OOXML archive.");
        }

        string fileName = EnsureXlsxExtension(metadata.Name ?? fileId);
        return new IngressStreamItem(
            FileName: fileName,
            ContentType: XlsxMimeType,
            FileSize: buffer.Length,
            SourceKind: sourceKind,
            SourceReference: sourceReference,
            Content: buffer);
    }

    private static async Task<MemoryStream> ReadBoundedRawStreamAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken effectiveToken,
        CancellationToken callerToken)
    {
        var memoryStream = new MemoryStream();
        try
        {
            await using Stream networkStream = await content.ReadAsStreamAsync(effectiveToken);
            byte[] chunk = new byte[16 * 1024];
            long totalRead = 0;

            while (true)
            {
                int bytesRead = await networkStream.ReadAsync(chunk.AsMemory(0, chunk.Length), effectiveToken);
                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > maxBytes)
                {
                    throw ImageIngestionException.ImageTooLarge(maxBytes);
                }

                memoryStream.Write(chunk, 0, bytesRead);
            }

            if (memoryStream.Length == 0)
            {
                throw ImageIngestionException.UnsupportedContentType("Google Drive returned an empty file body.");
            }

            memoryStream.Position = 0;
            return memoryStream;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            await memoryStream.DisposeAsync();
            throw;
        }
        catch (OperationCanceledException ex)
        {
            await memoryStream.DisposeAsync();
            throw ImageIngestionException.RequestTimeout(inner: ex);
        }
        catch
        {
            await memoryStream.DisposeAsync();
            throw;
        }
    }

    private static bool IsXlsxFile(string mime, string ext) =>
        string.Equals(mime, XlsxMimeType, StringComparison.OrdinalIgnoreCase) ||
        (string.Equals(mime, "application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
         string.Equals(ext, ".xlsx", StringComparison.OrdinalIgnoreCase));

    private static bool IsRejectedSpreadsheetFormat(string mime, string ext) =>
        ext is ".csv" or ".xls" ||
        string.Equals(mime, CsvMimeType, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mime, LegacyXlsMimeType, StringComparison.OrdinalIgnoreCase);

    private static bool HasZipOoxmlSignature(MemoryStream stream)
    {
        if (stream.Length < 4)
        {
            return false;
        }

        long orig = stream.Position;
        stream.Position = 0;
        Span<byte> header = stackalloc byte[4];
        int read = stream.Read(header);
        stream.Position = orig;
        return read == 4 && header[0] == (byte)'P' && header[1] == (byte)'K' && header[2] == 0x03 && header[3] == 0x04;
    }

    private static string EnsureXlsxExtension(string name)
    {
        string trimmed = name.Trim();
        return trimmed.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}.xlsx";
    }

    private static string GetExtensionForContentType(string? contentType) =>
        contentType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => ".jpg"
        };

    private void EnsureApiKeyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw ImageIngestionException.ProviderAuthRequired(
                "Google Drive API key is not configured on the server. Configure GoogleDrive:ApiKey using User Secrets or environment variables.");
        }
    }

    private async Task<DriveFileMetadata> GetFileMetadataAsync(
        string fileId,
        string? resourceKey,
        CancellationToken cancellationToken)
    {
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        string requestUrl = QueryHelpers.AddQueryString(
            $"{baseUrl}/files/{Uri.EscapeDataString(fileId)}",
            new Dictionary<string, string?>
            {
                ["fields"] = "id,name,mimeType,size,trashed,capabilities(canDownload)",
                ["supportsAllDrives"] = "true"
            });

        using HttpResponseMessage response = await SendDriveApiRequestAsync(
            requestUrl,
            fileId,
            resourceKey,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureDriveSuccessAsync(response, cancellationToken);

        DriveFileMetadata? metadata = await response.Content.ReadFromJsonAsync<DriveFileMetadata>(
            cancellationToken: cancellationToken);

        return metadata ?? throw ImageIngestionException.HttpError((int)response.StatusCode);
    }

    private async Task<DriveFileListResponse> ListFolderPageAsync(
        string folderId,
        string? resourceKey,
        string? pageToken,
        CancellationToken cancellationToken)
    {
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        var query = new Dictionary<string, string?>
        {
            ["q"] = $"'{folderId}' in parents and trashed = false",
            ["fields"] = "nextPageToken,files(id,name,mimeType,size,trashed,capabilities(canDownload))",
            ["pageSize"] = _options.PageSize.ToString(),
            ["orderBy"] = "name",
            ["includeItemsFromAllDrives"] = "true",
            ["supportsAllDrives"] = "true"
        };

        if (!string.IsNullOrWhiteSpace(pageToken))
        {
            query["pageToken"] = pageToken;
        }

        string requestUrl = QueryHelpers.AddQueryString($"{baseUrl}/files", query);

        using HttpResponseMessage response = await SendDriveApiRequestAsync(
            requestUrl,
            folderId,
            resourceKey,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureDriveSuccessAsync(response, cancellationToken);

        DriveFileListResponse? list = await response.Content.ReadFromJsonAsync<DriveFileListResponse>(
            cancellationToken: cancellationToken);

        return list ?? new DriveFileListResponse();
    }

    private async Task<RetrievedImage> DownloadFileMediaAsync(
        Uri originalSourceUrl,
        DriveFileMetadata metadata,
        string? resourceKey,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        string fileId = metadata.Id!;
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        string requestUrl = QueryHelpers.AddQueryString(
            $"{baseUrl}/files/{Uri.EscapeDataString(fileId)}",
            new Dictionary<string, string?>
            {
                ["alt"] = "media",
                ["supportsAllDrives"] = "true"
            });

        using HttpResponseMessage response = await SendDriveApiRequestAsync(
            requestUrl,
            fileId,
            resourceKey,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        await EnsureDriveSuccessAsync(response, cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        MemoryStream buffer = await ReadBoundedImageStreamAsync(
            response.Content,
            maxBytes,
            timeoutCts.Token,
            cancellationToken);

        return new RetrievedImage
        {
            Content = buffer,
            ContentType = metadata.MimeType,
            SourceUrl = originalSourceUrl,
            FinalSourceUrl = new Uri($"https://{DriveHost}/file/d/{fileId}/view", UriKind.Absolute),
            FileSize = buffer.Length,
            Strategy = StrategyName,
            OriginalFileName = string.IsNullOrWhiteSpace(metadata.Name) ? null : metadata.Name.Trim()
        };
    }

    private async Task<HttpResponseMessage> SendDriveApiRequestAsync(
        string requestUrl,
        string itemId,
        string? resourceKey,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        HttpClient client = _httpClientFactory.CreateClient(HttpClientName);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
        request.Headers.UserAgent.ParseAdd(DirectImageRetriever.UserAgent);
        request.Headers.TryAddWithoutValidation("X-Goog-Api-Key", _options.ApiKey);
        if (!string.IsNullOrEmpty(resourceKey))
        {
            request.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", $"{itemId}/{resourceKey}");
        }

        try
        {
            return await client.SendAsync(request, completionOption, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw ImageIngestionException.RequestTimeout(
                "The Google Drive API request timed out.",
                inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw ImageIngestionException.ConnectionTimeout(
                "Unable to connect to the Google Drive API.",
                inner: ex);
        }
    }

    private static async Task EnsureDriveSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? errorReason = null;
        string? errorMessage = null;
        try
        {
            DriveErrorEnvelope? envelope = await response.Content.ReadFromJsonAsync<DriveErrorEnvelope>(
                cancellationToken: cancellationToken);
            errorReason = envelope?.Error?.Errors?.FirstOrDefault()?.Reason;
            errorMessage = envelope?.Error?.Message;
        }
        catch
        {
            // Ignore non-JSON error body
        }

        int code = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                throw ImageIngestionException.HttpNotFound();

            case HttpStatusCode.Unauthorized:
                throw ImageIngestionException.ProviderAuthRequired(
                    "Google Drive API authentication failed or the file is private. Ensure the resource is shared as 'Anyone with the link' and the backend API key is valid.");

            case HttpStatusCode.Forbidden:
                if (string.Equals(errorReason, "rateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(errorReason, "userRateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(errorReason, "dailyLimitExceeded", StringComparison.OrdinalIgnoreCase))
                {
                    throw ImageIngestionException.HttpRateLimited();
                }

                if (string.Equals(errorReason, "keyInvalid", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(errorReason, "accessNotConfigured", StringComparison.OrdinalIgnoreCase))
                {
                    throw ImageIngestionException.ProviderAuthRequired(
                        "The configured Google Drive API key is invalid or Drive API v3 is not enabled for the project.");
                }

                if (string.Equals(errorReason, "cannotDownloadFile", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(errorReason, "cannotDownloadAbusiveFile", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ImageIngestionException(
                        ErrorCodes.HttpForbidden,
                        "Downloading this Google Drive file is restricted by the owner or Google Drive policy.",
                        isTransient: false,
                        upstreamStatusCode: 403);
                }

                throw ImageIngestionException.ProviderAuthRequired(
                    !string.IsNullOrWhiteSpace(errorMessage) && !errorMessage.Contains("key", StringComparison.OrdinalIgnoreCase)
                        ? $"Access to the Google Drive resource was denied: {errorMessage}"
                        : "This Google Drive resource is private or not publicly shared ('Anyone with the link' is required).");

            case HttpStatusCode.TooManyRequests:
                throw ImageIngestionException.HttpRateLimited();

            default:
                if (code >= 500 && code <= 599)
                {
                    throw ImageIngestionException.HttpServerError(code);
                }

                throw ImageIngestionException.HttpError(code);
        }
    }

    private void ValidateFileMetadataForImageDownload(DriveFileMetadata metadata)
    {
        if (metadata.Trashed == true)
        {
            throw ImageIngestionException.HttpNotFound();
        }

        if (metadata.Capabilities?.CanDownload == false)
        {
            throw new ImageIngestionException(
                ErrorCodes.HttpForbidden,
                "The owner has disabled downloading for this Google Drive file.",
                isTransient: false,
                upstreamStatusCode: 403);
        }

        string mime = metadata.MimeType?.Trim() ?? string.Empty;
        if (mime.StartsWith(GoogleAppsMimePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw ImageIngestionException.UnsupportedSource(
                "Google Docs, Sheets, Slides, and other Google Workspace files are not downloadable images.");
        }

        if (UnsupportedImageMimeTypes.Contains(mime))
        {
            string formatLabel = mime.Replace("image/", string.Empty, StringComparison.OrdinalIgnoreCase).ToUpperInvariant();
            throw ImageIngestionException.UnsupportedImageFormat(formatLabel);
        }

        bool isAllowedMime = SupportedImageMimeTypes.Contains(mime) ||
                             string.Equals(mime, "application/octet-stream", StringComparison.OrdinalIgnoreCase);
        if (!isAllowedMime)
        {
            throw ImageIngestionException.UnsupportedContentType(
                $"The Google Drive file MIME type '{mime}' is not a supported image format (JPEG, PNG, or WebP).");
        }

        if (long.TryParse(metadata.Size, out long declaredSize) && declaredSize > _options.MaxIndividualImageBytes)
        {
            throw ImageIngestionException.ImageTooLarge(_options.MaxIndividualImageBytes);
        }
    }

    private static bool IsFolderCandidateImage(DriveFileMetadata metadata)
    {
        string mime = metadata.MimeType?.Trim() ?? string.Empty;
        if (SupportedImageMimeTypes.Contains(mime))
        {
            return true;
        }

        if (string.Equals(mime, "application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(metadata.Name))
        {
            string ext = Path.GetExtension(metadata.Name).ToLowerInvariant();
            return ext is ".jpg" or ".jpeg" or ".png" or ".webp";
        }

        return false;
    }

    private static async Task<MemoryStream> ReadBoundedImageStreamAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken effectiveToken,
        CancellationToken callerToken)
    {
        MemoryStream? memoryStream = null;
        try
        {
            await using Stream networkStream = await content.ReadAsStreamAsync(effectiveToken);
            byte[] chunk = new byte[16 * 1024];
            int prefixCap = Math.Min(ClassificationPrefixBytes, chunk.Length);
            int prefixCount = 0;
            long totalRead = 0;

            while (prefixCount < prefixCap)
            {
                int bytesRead = await networkStream.ReadAsync(
                    chunk.AsMemory(prefixCount, prefixCap - prefixCount),
                    effectiveToken);
                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > maxBytes)
                {
                    throw ImageIngestionException.ImageTooLarge(maxBytes);
                }

                prefixCount += bytesRead;
            }

            if (prefixCount == 0)
            {
                throw ImageIngestionException.UnsupportedContentType("Google Drive returned an empty file body.");
            }

            ReadOnlySpan<byte> prefix = chunk.AsSpan(0, prefixCount);
            if (ImageValidator.TryMatchBinaryImageSignature(
                prefix,
                out _,
                out _,
                out _,
                out string? unsupportedFormatName))
            {
                if (unsupportedFormatName is not null)
                {
                    throw ImageIngestionException.UnsupportedImageFormat(unsupportedFormatName);
                }
            }
            else
            {
                throw ImageValidator.IsLikelyTextMarkupOrJson(prefix)
                    ? ImageIngestionException.UnsupportedContentType(
                        "The retrieved Google Drive resource is HTML, XML, SVG or JSON rather than a binary image.")
                    : ImageIngestionException.UnsupportedContentType();
            }

            memoryStream = new MemoryStream();
            memoryStream.Write(chunk, 0, prefixCount);

            while (true)
            {
                int bytesRead = await networkStream.ReadAsync(chunk.AsMemory(0, chunk.Length), effectiveToken);
                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > maxBytes)
                {
                    throw ImageIngestionException.ImageTooLarge(maxBytes);
                }

                memoryStream.Write(chunk, 0, bytesRead);
            }

            memoryStream.Position = 0;
            return memoryStream;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            memoryStream?.Dispose();
            throw;
        }
        catch (OperationCanceledException ex)
        {
            memoryStream?.Dispose();
            throw ImageIngestionException.RequestTimeout(inner: ex);
        }
        catch (ImageIngestionException)
        {
            memoryStream?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            memoryStream?.Dispose();
            throw ImageIngestionException.ImageDecodeFailed(
                "The Google Drive image transfer was interrupted before completion.",
                isTransient: true,
                inner: ex);
        }
    }

    private static bool TryClassifyUrl(
        Uri? uri,
        out DriveTarget target,
        out ImageIngestionException? error)
    {
        target = default;
        error = null;

        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        string host = uri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (host is not (DriveHost or DriveUserContentHost or DocsHost))
        {
            return false;
        }

        if (host == DocsHost)
        {
            error = ImageIngestionException.UnsupportedSource(
                "Google Docs, Sheets, Slides, and Forms URLs are not supported. Share a public image file or folder in Google Drive.");
            return true;
        }

        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Dictionary<string, StringValues> query = QueryHelpers.ParseQuery(uri.Query);

        string? resourceKey = GetQueryValue(query, "resourcekey");
        if (!string.IsNullOrEmpty(resourceKey) && !ResourceKeyRegex().IsMatch(resourceKey))
        {
            error = ImageIngestionException.InvalidUrl("The Google Drive resource key is malformed.");
            return true;
        }

        if (host == DriveUserContentHost)
        {
            if (segments.Length == 1 &&
                string.Equals(segments[0], "download", StringComparison.OrdinalIgnoreCase))
            {
                if (TryValidateId(GetQueryValue(query, "id"), "file", out string fileId, out error))
                {
                    target = new DriveTarget(DriveTargetKind.File, fileId, resourceKey);
                }
                return true;
            }

            error = ImageIngestionException.InvalidUrl("Unsupported Google Drive download URL format.");
            return true;
        }

        if (segments.Length == 0)
        {
            error = ImageIngestionException.InvalidUrl("The Google Drive URL is missing a file or folder ID.");
            return true;
        }

        // Folder patterns:
        // /drive/folders/{FOLDER_ID}
        // /drive/u/{n}/folders/{FOLDER_ID}
        // /drive/mobile/folders/{FOLDER_ID}
        if (string.Equals(segments[0], "drive", StringComparison.OrdinalIgnoreCase))
        {
            int foldersIndex = Array.FindIndex(segments, s => string.Equals(s, "folders", StringComparison.OrdinalIgnoreCase));
            if (foldersIndex >= 0 && foldersIndex + 1 < segments.Length)
            {
                if (TryValidateId(segments[foldersIndex + 1], "folder", out string folderId, out error))
                {
                    target = new DriveTarget(DriveTargetKind.Folder, folderId, resourceKey);
                }
                return true;
            }

            if (!ContainsSegment(segments, "file"))
            {
                error = ImageIngestionException.UnsupportedSource(
                    "Unsupported Google Drive directory URL. Share a direct folder link (https://drive.google.com/drive/folders/{FOLDER_ID}) or file link.");
                return true;
            }
        }

        // File pattern 1: /file/d/{FILE_ID}[/...] or /file/u/{n}/d/{FILE_ID}[/...]
        if (string.Equals(segments[0], "file", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length >= 3 && string.Equals(segments[1], "d", StringComparison.OrdinalIgnoreCase))
            {
                if (TryValidateId(segments[2], "file", out string fileId, out error))
                {
                    target = new DriveTarget(DriveTargetKind.File, fileId, resourceKey);
                }
                return true;
            }

            if (segments.Length >= 5 &&
                string.Equals(segments[1], "u", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(segments[2], out _) &&
                string.Equals(segments[3], "d", StringComparison.OrdinalIgnoreCase))
            {
                if (TryValidateId(segments[4], "file", out string fileId, out error))
                {
                    target = new DriveTarget(DriveTargetKind.File, fileId, resourceKey);
                }
                return true;
            }

            error = ImageIngestionException.InvalidUrl("The Google Drive file URL is missing a valid file ID.");
            return true;
        }

        // File pattern 2: /open?id={FILE_ID} or /uc?id={FILE_ID}
        if (segments.Length == 1 &&
            (string.Equals(segments[0], "open", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(segments[0], "uc", StringComparison.OrdinalIgnoreCase)))
        {
            if (TryValidateId(GetQueryValue(query, "id"), "file", out string fileId, out error))
            {
                target = new DriveTarget(DriveTargetKind.File, fileId, resourceKey);
            }
            return true;
        }

        error = ImageIngestionException.InvalidUrl(
            "Unsupported Google Drive URL format. Expected a file URL (https://drive.google.com/file/d/{ID}/view) or folder URL (https://drive.google.com/drive/folders/{ID}).");
        return true;
    }

    private static bool TryValidateId(
        string? rawId,
        string kindLabel,
        out string validatedId,
        out ImageIngestionException? error)
    {
        validatedId = rawId?.Trim() ?? string.Empty;
        if (validatedId.Length == 0)
        {
            error = ImageIngestionException.InvalidUrl($"The Google Drive URL is missing a {kindLabel} ID.");
            return false;
        }

        if (!DriveIdRegex().IsMatch(validatedId))
        {
            error = ImageIngestionException.InvalidUrl($"The Google Drive {kindLabel} ID is invalid or malformed.");
            return false;
        }

        error = null;
        return true;
    }

    private static bool ContainsSegment(string[] segments, string target) =>
        segments.Any(s => string.Equals(s, target, StringComparison.OrdinalIgnoreCase));

    private static string? GetQueryValue(Dictionary<string, StringValues> query, string key)
    {
        foreach (var pair in query)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                string? val = pair.Value.FirstOrDefault();
                return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
            }
        }
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{10,128}$")]
    private static partial Regex DriveIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{4,128}$")]
    private static partial Regex ResourceKeyRegex();

    private sealed class DriveFileMetadata
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("mimeType")]
        public string? MimeType { get; set; }

        [JsonPropertyName("size")]
        public string? Size { get; set; }

        [JsonPropertyName("trashed")]
        public bool? Trashed { get; set; }

        [JsonPropertyName("capabilities")]
        public DriveCapabilities? Capabilities { get; set; }
    }

    private sealed class DriveCapabilities
    {
        [JsonPropertyName("canDownload")]
        public bool? CanDownload { get; set; }
    }

    private sealed class DriveFileListResponse
    {
        [JsonPropertyName("nextPageToken")]
        public string? NextPageToken { get; set; }

        [JsonPropertyName("files")]
        public List<DriveFileMetadata>? Files { get; set; }
    }

    private sealed class DriveErrorEnvelope
    {
        [JsonPropertyName("error")]
        public DriveErrorBody? Error { get; set; }
    }

    private sealed class DriveErrorBody
    {
        [JsonPropertyName("code")]
        public int Code { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("errors")]
        public List<DriveErrorReason>? Errors { get; set; }
    }

    private sealed class DriveErrorReason
    {
        [JsonPropertyName("reason")]
        public string? Reason { get; set; }
    }
}