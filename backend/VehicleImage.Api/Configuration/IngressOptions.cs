using System.ComponentModel.DataAnnotations;

namespace VehicleImage.Api.Configuration;

public sealed class IngressOptions
{
    public const string SectionName = "Ingress";

    public const long AbsoluteMaxBatchBytes = 50 * 1024 * 1024; // 50 MB

    [Range(1024, 50 * 1024 * 1024)]
    public long MaxFileBytes { get; set; } = 15 * 1024 * 1024; // 15 MB

    [Range(1024, AbsoluteMaxBatchBytes)]
    public long MaxTotalBatchBytes { get; set; } = AbsoluteMaxBatchBytes; // 50 MB

    [Range(1, 120)]
    public int TimeoutSeconds { get; set; } = 20;

    [Required(AllowEmptyStrings = false)]
    public string GoogleSheetsBaseUrl { get; set; } = "https://docs.google.com";
}
