using System.ComponentModel.DataAnnotations;

namespace VehicleImage.Api.Configuration;

public sealed class GoogleDriveOptions
{
    public const string SectionName = "GoogleDrive";

    public string ApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ApiBaseUrl { get; set; } = "https://www.googleapis.com/drive/v3";

    [Range(1, 50)]
    public int MaxFolderImages { get; set; } = 10;

    [Range(1024, 104_857_600)]
    public long MaxIndividualImageBytes { get; set; } = 20 * 1024 * 1024; // 20 MB

    [Range(1024, 524_288_000)]
    public long MaxTotalFolderDownloadBytes { get; set; } = 100 * 1024 * 1024; // 100 MB

    [Range(1, 120)]
    public int TimeoutSeconds { get; set; } = 15;

    [Range(1, 100)]
    public int PageSize { get; set; } = 50;
}
