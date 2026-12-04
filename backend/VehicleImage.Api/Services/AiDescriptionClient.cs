using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public sealed class AiDescriptionClient : IAiDescriptionClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<AiDescriptionClient> _logger;

    public AiDescriptionClient(HttpClient httpClient, ILogger<AiDescriptionClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<VehicleDescriptionOutput>> GenerateDescriptionsAsync(
        IReadOnlyList<VehicleDescriptionInput> vehicles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vehicles);

        if (vehicles.Count == 0)
        {
            return [];
        }

        var payload = new GenerateDescriptionsPayload(vehicles);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsJsonAsync("generate-descriptions", payload, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ImageIngestionException(
                ErrorCodes.RequestTimeout,
                "AI description worker timed out while generating vehicle descriptions.",
                isTransient: true,
                httpStatusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to connect to AI description worker.");
            throw new ImageIngestionException(
                ErrorCodes.HttpServerError,
                "AI description generation service is currently unavailable.",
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
                    $"AI description worker returned HTTP {statusCode}.",
                    isTransient: transient,
                    upstreamStatusCode: statusCode,
                    httpStatusCode: StatusCodes.Status502BadGateway);
            }

            GenerateDescriptionsResponsePayload? result;
            try
            {
                result = await response.Content.ReadFromJsonAsync<GenerateDescriptionsResponsePayload>(
                    cancellationToken: cancellationToken);
            }
            catch (JsonException ex)
            {
                throw new ImageIngestionException(
                    ErrorCodes.HttpError,
                    "AI description worker returned an invalid JSON response.",
                    isTransient: false,
                    httpStatusCode: StatusCodes.Status502BadGateway,
                    innerException: ex);
            }

            return result?.Results ?? [];
        }
    }

    private sealed record GenerateDescriptionsPayload(
        [property: JsonPropertyName("vehicles")] IReadOnlyList<VehicleDescriptionInput> Vehicles
    );

    private sealed record GenerateDescriptionsResponsePayload(
        [property: JsonPropertyName("results")] List<VehicleDescriptionOutput> Results
    );
}
