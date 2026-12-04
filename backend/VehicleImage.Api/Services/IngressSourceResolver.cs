using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Models;
using VehicleImage.Api.Retrieval;
using VehicleImage.Api.Security;

namespace VehicleImage.Api.Services;

public sealed partial class IngressSourceResolver : IIngressSourceResolver
{
    public const string SsrfGuardedHttpClientName = "IngressSsrfGuardedClient";
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string GoogleDocsHost = "docs.google.com";
    private const int MaxRedirects = 5;

    private static readonly Dictionary<string, string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly UrlValidator _urlValidator;
    private readonly GoogleDriveApiRetriever _googleDriveRetriever;
    private readonly IngressOptions _options;
    private readonly RetrievalOptions _retrievalOptions;
    private readonly ILogger<IngressSourceResolver> _logger;

    public IngressSourceResolver(
        IHttpClientFactory httpClientFactory,
        UrlValidator urlValidator,
        GoogleDriveApiRetriever googleDriveRetriever,
        IOptions<IngressOptions> options,
        IOptions<RetrievalOptions> retrievalOptions,
        ILogger<IngressSourceResolver> logger)
    {
        _httpClientFactory = httpClientFactory;
        _urlValidator = urlValidator;
        _googleDriveRetriever = googleDriveRetriever;
        _options = options.Value;
        _retrievalOptions = retrievalOptions.Value;
        _logger = logger;
    }

    public async Task<IngressBatchResult> ResolveAsync(
        IReadOnlyList<IFormFile>? files,
        IReadOnlyList<string>? sourceUrls,
        CancellationToken cancellationToken = default)
    {
        List<IFormFile> normalizedFiles = files?.Where(f => f is not null).ToList() ?? [];
        List<string> normalizedUrls = NormalizeSourceUrls(sourceUrls);

        if (normalizedFiles.Count == 0 && normalizedUrls.Count == 0)
        {
            throw new ValidationException("At least one file (.xlsx or supported image) or source URL must be provided.");
        }

        var workbooks = new List<IngressStreamItem>();
        var images = new List<IngressStreamItem>();
        var externalUrls = new List<string>();
        var warnings = new List<string>();
        var seenExternalUrls = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            // 1. Validate & buffer local multipart files (strict 15 MB/file and 50 MB/batch limits)
            await ResolveMultipartFilesAsync(normalizedFiles, workbooks, images, cancellationToken);

            // 2. Classify & resolve submitted URLs (Google Sheets, Google Drive, or direct/HTML image URLs)
            foreach (string rawUrl in normalizedUrls)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Uri validatedUri = _urlValidator.Validate(rawUrl);

                string pathExt = Path.GetExtension(validatedUri.AbsolutePath).ToLowerInvariant();
                if (pathExt is ".csv" or ".xls")
                {
                    throw new ValidationException(
                        $"CSV (.csv) and legacy Excel (.xls) URLs are not supported ('{UrlValidator.RedactForLogging(validatedUri)}').");
                }

                if (TryParseGoogleSheetsTarget(validatedUri, out string? sheetId, out string? gid) &&
                    sheetId is not null)
                {
                    IngressStreamItem sheetWorkbook = await FetchGoogleSheetAsXlsxAsync(
                        validatedUri,
                        sheetId,
                        gid,
                        cancellationToken);
                    workbooks.Add(sheetWorkbook);
                    continue;
                }

                if (GoogleDriveApiRetriever.IsGoogleDriveHost(validatedUri))
                {
                    DriveIngressOutcome driveOutcome = await _googleDriveRetriever.RetrieveIngressTargetAsync(
                        validatedUri,
                        _options.MaxFileBytes,
                        cancellationToken);

                    workbooks.AddRange(driveOutcome.Workbooks);
                    images.AddRange(driveOutcome.Images);
                    warnings.AddRange(driveOutcome.Warnings);
                    continue;
                }

                if (seenExternalUrls.Add(validatedUri.AbsoluteUri))
                {
                    externalUrls.Add(validatedUri.AbsoluteUri);
                }
            }

            return new IngressBatchResult(
                BatchId: Guid.NewGuid(),
                WorkbookStreams: workbooks,
                ImageStreams: images,
                ExternalImageUrls: externalUrls,
                SourceWarnings: warnings);
        }
        catch
        {
            foreach (IngressStreamItem item in workbooks)
            {
                await item.DisposeAsync();
            }

            foreach (IngressStreamItem item in images)
            {
                await item.DisposeAsync();
            }

            throw;
        }
    }

    private async Task ResolveMultipartFilesAsync(
        IReadOnlyList<IFormFile> files,
        List<IngressStreamItem> workbooks,
        List<IngressStreamItem> images,
        CancellationToken cancellationToken)
    {
        long totalBatchBytes = 0;

        foreach (IFormFile file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string fileName = Path.GetFileName(file.FileName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = "upload";
            }

            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            string contentType = file.ContentType?.Trim() ?? string.Empty;

            if (ext is ".csv" or ".xls" ||
                string.Equals(contentType, "text/csv", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(contentType, "application/vnd.ms-excel", StringComparison.OrdinalIgnoreCase))
            {
                throw new ValidationException(
                    $"CSV (.csv) and legacy Excel (.xls) files are not supported ('{fileName}'). Upload .xlsx workbooks or .jpg/.jpeg/.png/.webp images.");
            }

            if (file.Length <= 0)
            {
                throw new ValidationException($"Uploaded file '{fileName}' is empty.");
            }

            if (file.Length > _options.MaxFileBytes)
            {
                throw new ValidationException(
                    $"Uploaded file '{fileName}' exceeds the maximum per-file limit of {_options.MaxFileBytes / (1024 * 1024)} MB.");
            }

            totalBatchBytes += file.Length;
            if (totalBatchBytes > _options.MaxTotalBatchBytes)
            {
                throw new ValidationException(
                    $"Total uploaded batch size exceeds the maximum limit of {_options.MaxTotalBatchBytes / (1024 * 1024)} MB.");
            }

            if (string.Equals(ext, ".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                var ms = new MemoryStream();
                await using (Stream uploadStream = file.OpenReadStream())
                {
                    await uploadStream.CopyToAsync(ms, cancellationToken);
                }

                if (!HasZipOoxmlSignature(ms))
                {
                    await ms.DisposeAsync();
                    throw new ValidationException(
                        $"Uploaded file '{fileName}' does not have a valid .xlsx archive signature.");
                }

                ms.Position = 0;
                workbooks.Add(new IngressStreamItem(
                    FileName: fileName,
                    ContentType: XlsxContentType,
                    FileSize: ms.Length,
                    SourceKind: "LocalFile",
                    SourceReference: fileName,
                    Content: ms));
                continue;
            }

            if (SupportedImageExtensions.TryGetValue(ext, out string? mappedImageMime))
            {
                var ms = new MemoryStream();
                await using (Stream uploadStream = file.OpenReadStream())
                {
                    await uploadStream.CopyToAsync(ms, cancellationToken);
                }

                ms.Position = 0;
                images.Add(new IngressStreamItem(
                    FileName: fileName,
                    ContentType: mappedImageMime,
                    FileSize: ms.Length,
                    SourceKind: "LocalFile",
                    SourceReference: fileName,
                    Content: ms));
                continue;
            }

            throw new ValidationException(
                $"Unsupported file type '{fileName}'. Accepted formats are .xlsx, .jpg, .jpeg, .png, and .webp.");
        }
    }

    private async Task<IngressStreamItem> FetchGoogleSheetAsXlsxAsync(
        Uri originalUri,
        string sheetId,
        string? gid,
        CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["format"] = "xlsx"
        };

        if (!string.IsNullOrWhiteSpace(gid))
        {
            query["gid"] = gid;
        }

        string sheetsBase = _options.GoogleSheetsBaseUrl.TrimEnd('/');
        string exportUrl = QueryHelpers.AddQueryString(
            $"{sheetsBase}/spreadsheets/d/{Uri.EscapeDataString(sheetId)}/export",
            query);

        Uri currentUri = _urlValidator.Validate(exportUrl);
        HttpClient client = _httpClientFactory.CreateClient(SsrfGuardedHttpClientName);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        CancellationToken effectiveToken = timeoutCts.Token;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.TryAddWithoutValidation("User-Agent", _retrievalOptions.UserAgent);

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, effectiveToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw ImageIngestionException.RequestTimeout("Downloading the Google Sheet timed out.", ex);
            }
            catch (HttpRequestException ex)
            {
                if (ex.InnerException is ImageIngestionException ingestionEx)
                {
                    throw ingestionEx;
                }

                throw ImageIngestionException.ConnectionTimeout("Unable to connect to Google Sheets.", ex);
            }

            using (response)
            {
                if (IsRedirectStatusCode(response.StatusCode))
                {
                    if (hop >= MaxRedirects)
                    {
                        throw ImageIngestionException.RedirectLimitExceeded(MaxRedirects);
                    }

                    string? location = response.Headers.Location?.OriginalString;
                    currentUri = _urlValidator.ValidateRedirectTarget(currentUri, location);

                    string redirectHost = currentUri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
                    if (redirectHost == "accounts.google.com" ||
                        redirectHost.EndsWith(".accounts.google.com", StringComparison.Ordinal))
                    {
                        throw ImageIngestionException.ProviderAuthRequired(
                            "This Google Sheet is private or requires sign-in. Share it as 'Anyone with the link'.");
                    }

                    continue;
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    throw ImageIngestionException.HttpNotFound();
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw ImageIngestionException.ProviderAuthRequired(
                        "This Google Sheet is not publicly accessible ('Anyone with the link' permission is required).");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw ImageIngestionException.HttpError((int)response.StatusCode);
                }

                MemoryStream buffer = await ReadBoundedStreamAsync(
                    response.Content,
                    _options.MaxFileBytes,
                    effectiveToken,
                    cancellationToken);

                if (!HasZipOoxmlSignature(buffer))
                {
                    await buffer.DisposeAsync();
                    throw ImageIngestionException.ProviderAuthRequired(
                        "Google Sheets did not return a valid .xlsx export. Ensure the sheet is shared as 'Anyone with the link'.");
                }

                _logger.LogInformation(
                    "Exported Google Sheet {SheetId} as .xlsx ({ByteCount} bytes).",
                    sheetId,
                    buffer.Length);

                return new IngressStreamItem(
                    FileName: $"google-sheet-{sheetId}.xlsx",
                    ContentType: XlsxContentType,
                    FileSize: buffer.Length,
                    SourceKind: "GoogleSheets",
                    SourceReference: originalUri.AbsoluteUri,
                    Content: buffer);
            }
        }

        throw ImageIngestionException.RedirectLimitExceeded(MaxRedirects);
    }

    internal static bool TryParseGoogleSheetsTarget(Uri uri, out string? sheetId, out string? gid)
    {
        sheetId = null;
        gid = null;

        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        string host = uri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (host != GoogleDocsHost)
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Expected: /spreadsheets/d/{sheetId}[/edit|export|...]
        // Also supports /spreadsheets/u/{n}/d/{sheetId}[/...]
        if (segments.Length >= 3 && string.Equals(segments[0], "spreadsheets", StringComparison.OrdinalIgnoreCase))
        {
            int dIndex = Array.FindIndex(segments, s => string.Equals(s, "d", StringComparison.OrdinalIgnoreCase));
            if (dIndex >= 1 && dIndex + 1 < segments.Length)
            {
                string candidateId = segments[dIndex + 1].Trim();
                if (!SheetIdRegex().IsMatch(candidateId))
                {
                    throw ImageIngestionException.InvalidUrl("The Google Sheets ID in the URL is malformed.");
                }

                sheetId = candidateId;

                var query = QueryHelpers.ParseQuery(uri.Query);
                if (query.TryGetValue("gid", out var qGid) &&
                    !string.IsNullOrWhiteSpace(qGid.FirstOrDefault()) &&
                    GidRegex().IsMatch(qGid.FirstOrDefault()!.Trim()))
                {
                    gid = qGid.FirstOrDefault()!.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(uri.Fragment))
                {
                    string frag = uri.Fragment.TrimStart('#');
                    var fragQuery = QueryHelpers.ParseQuery(frag);
                    if (fragQuery.TryGetValue("gid", out var fGid) &&
                        !string.IsNullOrWhiteSpace(fGid.FirstOrDefault()) &&
                        GidRegex().IsMatch(fGid.FirstOrDefault()!.Trim()))
                    {
                        gid = fGid.FirstOrDefault()!.Trim();
                    }
                }

                return true;
            }
        }

        return false;
    }

    private static List<string> NormalizeSourceUrls(IReadOnlyList<string>? sourceUrls)
    {
        var result = new List<string>();
        if (sourceUrls is null)
        {
            return result;
        }

        foreach (string? entry in sourceUrls)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            // Support newline-separated URLs within a single form field entry as well
            foreach (string line in entry.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    result.Add(line);
                }
            }
        }

        return result;
    }

    private static async Task<MemoryStream> ReadBoundedStreamAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken effectiveToken,
        CancellationToken callerToken)
    {
        var ms = new MemoryStream();
        try
        {
            await using Stream networkStream = await content.ReadAsStreamAsync(effectiveToken);
            byte[] buffer = new byte[16 * 1024];
            long totalRead = 0;

            while (true)
            {
                int read = await networkStream.ReadAsync(buffer.AsMemory(0, buffer.Length), effectiveToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw ImageIngestionException.ImageTooLarge(maxBytes);
                }

                ms.Write(buffer, 0, read);
            }

            if (ms.Length == 0)
            {
                throw ImageIngestionException.UnsupportedContentType("The remote spreadsheet export returned an empty response.");
            }

            ms.Position = 0;
            return ms;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            await ms.DisposeAsync();
            throw;
        }
        catch (OperationCanceledException ex)
        {
            await ms.DisposeAsync();
            throw ImageIngestionException.RequestTimeout("Downloading the remote spreadsheet timed out.", ex);
        }
        catch
        {
            await ms.DisposeAsync();
            throw;
        }
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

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

    public static bool IsNonPublicIpAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && bytes.Length == 4)
        {
            // 0.0.0.0/8, 10.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10
            return bytes[0] == 0 ||
                   bytes[0] == 10 ||
                   bytes[0] == 127 ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return address.Equals(IPAddress.IPv6None) ||
                   address.IsIPv6LinkLocal ||
                   address.IsIPv6Multicast ||
                   address.IsIPv6SiteLocal ||
                   (bytes[0] & 0xFE) == 0xFC; // Unique local fc00::/7
        }

        return false;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{10,128}$")]
    private static partial Regex SheetIdRegex();

    [GeneratedRegex(@"^[0-9]{1,20}$")]
    private static partial Regex GidRegex();
}
