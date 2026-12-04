using System.ComponentModel.DataAnnotations;

namespace VehicleImage.Api.Configuration;

public sealed class AwsS3Options
{
    public const string SectionName = "AwsS3";

    [Required(AllowEmptyStrings = false)]
    public string BucketName { get; set; } = "vehicle-image-staging-dev";

    [Required(AllowEmptyStrings = false)]
    public string Region { get; set; } = "ap-south-1";

    [Required(AllowEmptyStrings = false)]
    public string StagingPrefix { get; set; } = "staging";

    [Required(AllowEmptyStrings = false)]
    public string VehiclesPrefix { get; set; } = "vehicles";

    [Range(1, 1440)]
    public int PresignedUrlExpiryMinutes { get; set; } = 60;

    [Range(1, 64)]
    public int MaxImageDownloadConcurrency { get; set; } = 8;
}
