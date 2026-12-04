using System.Text.Json.Serialization;

namespace VehicleImage.Api.Models;

public sealed record ColumnMappingResult
{
    [JsonPropertyName("make")]
    public string? Make { get; init; }

    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("variant")]
    public string? Variant { get; init; }

    [JsonPropertyName("year")]
    public string? Year { get; init; }

    [JsonPropertyName("vin_or_stock_number")]
    public string? VinOrStockNumber { get; init; }

    [JsonPropertyName("km_ran")]
    public string? KmRan { get; init; }

    [JsonPropertyName("fuel_type")]
    public string? FuelType { get; init; }

    [JsonPropertyName("transmission")]
    public string? Transmission { get; init; }

    [JsonPropertyName("asking_price")]
    public string? AskingPrice { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("image_url_columns")]
    public List<string> ImageUrlColumns { get; init; } = [];

    [JsonPropertyName("unmapped_headers")]
    public List<string> UnmappedHeaders { get; init; } = [];
}

public sealed record MappedVehicleCandidate(
    string? Make,
    string? Model,
    string? Variant,
    int? Year,
    string? VinOrStockNumber,
    int? KmRan,
    string? FuelType,
    string? Transmission,
    decimal? AskingPrice,
    string? Description,
    List<string> ImageUrls,
    Dictionary<string, string> Metadata,
    string MetadataJson,
    string ValidationStatus,
    List<string> MissingFields,
    string SourceWorkbook
);
