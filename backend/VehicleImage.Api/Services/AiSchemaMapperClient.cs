using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public sealed class AiSchemaMapperClient : IAiSchemaMapperClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<AiSchemaMapperClient> _logger;

    public AiSchemaMapperClient(HttpClient httpClient, ILogger<AiSchemaMapperClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<ColumnMappingResult> MapColumnsAsync(
        IReadOnlyList<string> headers,
        IReadOnlyList<Dictionary<string, string>> sampleRows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(sampleRows);

        if (headers.Count == 0)
        {
            return new ColumnMappingResult();
        }

        var payload = new MapColumnsPayload(headers, sampleRows);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsJsonAsync("map-columns", payload, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ImageIngestionException(
                ErrorCodes.RequestTimeout,
                "AI schema mapping worker timed out while analyzing workbook columns.",
                isTransient: true,
                httpStatusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to connect to AI schema mapping worker.");
            throw new ImageIngestionException(
                ErrorCodes.HttpServerError,
                "AI schema mapping service is currently unavailable.",
                isTransient: true,
                httpStatusCode: StatusCodes.Status502BadGateway,
                innerException: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                int statusCode = (int)response.StatusCode;
                bool transient = statusCode >= 500 || statusCode == 429;
                throw new ImageIngestionException(
                    ErrorCodes.HttpServerError,
                    $"AI schema mapping worker returned HTTP {statusCode}.",
                    isTransient: transient,
                    upstreamStatusCode: statusCode,
                    httpStatusCode: StatusCodes.Status502BadGateway);
            }

            ColumnMappingResult? rawResult;
            try
            {
                rawResult = await response.Content.ReadFromJsonAsync<ColumnMappingResult>(cancellationToken: cancellationToken);
            }
            catch (JsonException ex)
            {
                throw new ImageIngestionException(
                    ErrorCodes.HttpError,
                    "AI schema mapping worker returned an invalid JSON response.",
                    isTransient: false,
                    httpStatusCode: StatusCodes.Status502BadGateway,
                    innerException: ex);
            }

            if (rawResult is null)
            {
                throw new ImageIngestionException(
                    ErrorCodes.HttpError,
                    "AI schema mapping worker returned an empty mapping payload.",
                    isTransient: false,
                    httpStatusCode: StatusCodes.Status502BadGateway);
            }

            return Sanitize(rawResult, headers);
        }
    }

    private static ColumnMappingResult Sanitize(ColumnMappingResult raw, IReadOnlyList<string> headers)
    {
        var validHeaders = new HashSet<string>(headers, StringComparer.Ordinal);
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        string? Claim(string? candidate)
        {
            if (!string.IsNullOrEmpty(candidate) && validHeaders.Contains(candidate) && claimed.Add(candidate))
            {
                return candidate;
            }
            return null;
        }

        string? make = Claim(raw.Make);
        string? model = Claim(raw.Model);
        string? variant = Claim(raw.Variant);
        string? year = Claim(raw.Year);
        string? vinOrStock = Claim(raw.VinOrStockNumber);
        string? kmRan = Claim(raw.KmRan);
        string? fuelType = Claim(raw.FuelType);
        string? transmission = Claim(raw.Transmission);
        string? askingPrice = Claim(raw.AskingPrice);
        string? description = Claim(raw.Description);

        var imageCols = new List<string>();
        foreach (string col in raw.ImageUrlColumns ?? [])
        {
            if (!string.IsNullOrEmpty(col) && validHeaders.Contains(col) && claimed.Add(col))
            {
                imageCols.Add(col);
            }
        }

        var unmapped = new List<string>();
        var seenUnmapped = new HashSet<string>(StringComparer.Ordinal);
        foreach (string col in raw.UnmappedHeaders ?? [])
        {
            if (!string.IsNullOrEmpty(col) && validHeaders.Contains(col) && !claimed.Contains(col) && seenUnmapped.Add(col))
            {
                unmapped.Add(col);
            }
        }

        foreach (string col in headers)
        {
            if (!claimed.Contains(col) && seenUnmapped.Add(col))
            {
                unmapped.Add(col);
            }
        }

        return new ColumnMappingResult
        {
            Make = make,
            Model = model,
            Variant = variant,
            Year = year,
            VinOrStockNumber = vinOrStock,
            KmRan = kmRan,
            FuelType = fuelType,
            Transmission = transmission,
            AskingPrice = askingPrice,
            Description = description,
            ImageUrlColumns = imageCols,
            UnmappedHeaders = unmapped
        };
    }

    private sealed record MapColumnsPayload(
        [property: JsonPropertyName("headers")] IReadOnlyList<string> Headers,
        [property: JsonPropertyName("sampleRows")] IReadOnlyList<Dictionary<string, string>> SampleRows
    );
}
