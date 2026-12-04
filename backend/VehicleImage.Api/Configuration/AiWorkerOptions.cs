using System.ComponentModel.DataAnnotations;

namespace VehicleImage.Api.Configuration;

public sealed class AiWorkerOptions
{
    public const string SectionName = "AiWorker";

    [Required(AllowEmptyStrings = false)]
    public string BaseUrl { get; set; } = "http://localhost:8001";

    [Range(1, 300)]
    public int TimeoutSeconds { get; set; } = 30;
}
