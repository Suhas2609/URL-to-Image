using System.Text.Json.Serialization;

namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record PromotedS3ObjectResult(
    string PermKey,
    string PermUrl
);

public sealed record CommitStagedImageItem
{
    public string StagingKey { get; init; } = string.Empty;
    public int DisplayOrder { get; init; } = 1;
    public bool IsPrimary { get; init; }
    public string? ContentType { get; init; }
    public long SizeBytes { get; init; } = 1;
    public int Width { get; init; } = 1;
    public int Height { get; init; } = 1;
    public string? Sha256 { get; init; }
}

public sealed record CommitStagedVehicleItem
{
    public string? CandidateId { get; init; }
    public string? Make { get; init; }
    public string? Model { get; init; }
    public string? Variant { get; init; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Year { get; init; }

    public string? VinOrStockNumber { get; init; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? KmRan { get; init; }

    public string? FuelType { get; init; }
    public string? Transmission { get; init; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? AskingPrice { get; init; }

    public string? Description { get; init; }
    public Dictionary<string, string>? Metadata { get; init; }
    public string? MetadataJson { get; init; }
    public List<CommitStagedImageItem>? Images { get; init; }
    public List<CommitStagedImageItem>? StagedImages { get; init; }

    public List<CommitStagedImageItem> ResolveImages()
        => (Images is { Count: > 0 } ? Images : StagedImages) ?? [];
}

public sealed record CommitStagedBatchRequest(
    Guid BatchId,
    List<CommitStagedVehicleItem> Vehicles
);

public sealed record CommitStagedBatchResponse(
    Guid BatchId,
    int CommittedCount,
    int SkippedCount,
    List<Guid> CreatedVehicleIds,
    List<string> Warnings
);
