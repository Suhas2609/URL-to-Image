using System.Text.Json.Serialization;

namespace VehicleImage.Api.Models;

public sealed record VehicleDescriptionInput
{
    [JsonPropertyName("candidate_id")]
    public required string CandidateId { get; init; }

    [JsonPropertyName("make")]
    public string? Make { get; init; }

    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("variant")]
    public string? Variant { get; init; }

    [JsonPropertyName("year")]
    public int? Year { get; init; }

    [JsonPropertyName("vin_or_stock_number")]
    public string? VinOrStockNumber { get; init; }

    [JsonPropertyName("km_ran")]
    public int? KmRan { get; init; }

    [JsonPropertyName("fuel_type")]
    public string? FuelType { get; init; }

    [JsonPropertyName("transmission")]
    public string? Transmission { get; init; }

    [JsonPropertyName("asking_price")]
    public decimal? AskingPrice { get; init; }

    [JsonPropertyName("existing_description")]
    public string? ExistingDescription { get; init; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string> Metadata { get; init; } = [];
}

public sealed record VehicleDescriptionOutput
{
    [JsonPropertyName("candidate_id")]
    public string CandidateId { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("was_generated")]
    public bool WasGenerated { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

public sealed record StagedS3ObjectResult(
    string StagingKey,
    string PreviewUrl,
    long SizeBytes,
    string ContentType
);

public sealed record StagedImageItem(
    string StagingKey,
    string PreviewUrl,
    int DisplayOrder,
    bool IsPrimary,
    string ContentType,
    long SizeBytes,
    string Status = "Staged",
    int Width = 1,
    int Height = 1,
    string? Sha256 = null
);

public sealed record StagedImageFailure(
    string SourceUrl,
    string Reason,
    string Status = "Failed"
);

public sealed record StagedVehicleItem(
    string CandidateId,
    string? Make,
    string? Model,
    string? Variant,
    int? Year,
    string? VinOrStockNumber,
    int? KmRan,
    string? FuelType,
    string? Transmission,
    decimal? AskingPrice,
    string Description,
    bool DescriptionGenerated,
    string? DescriptionError,
    List<StagedImageItem> StagedImages,
    List<StagedImageFailure> FailedImages,
    Dictionary<string, string> Metadata,
    string MetadataJson,
    string ValidationStatus,
    List<string> MissingFields,
    string SourceWorkbook
);
