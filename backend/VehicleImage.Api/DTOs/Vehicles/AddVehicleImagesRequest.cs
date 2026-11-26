using System.ComponentModel.DataAnnotations;

namespace VehicleImage.Api.DTOs.Vehicles;

public sealed class AddVehicleImagesRequest : IValidatableObject
{
    [StringLength(2048)]
    public string? ImageUrl { get; set; }

    public IReadOnlyList<string>? ImageUrls { get; set; }

    public IReadOnlyList<string> GetNormalizedSourceUrls() =>
        CreateVehicleRequest.NormalizeSourceUrls(ImageUrl, ImageUrls);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        IReadOnlyList<string> urls = GetNormalizedSourceUrls();
        if (urls.Count == 0)
        {
            yield return new ValidationResult(
                "At least one image URL is required (ImageUrl or ImageUrls).",
                [nameof(ImageUrl), nameof(ImageUrls)]);
        }
        else if (urls.Count > CreateVehicleRequest.MaxSourceUrls)
        {
            yield return new ValidationResult(
                $"A maximum of {CreateVehicleRequest.MaxSourceUrls} source URLs may be submitted per request.",
                [nameof(ImageUrls)]);
        }

        foreach (string url in urls)
        {
            if (url.Length > 2048)
            {
                yield return new ValidationResult(
                    "Each source URL must not exceed 2048 characters.",
                    [nameof(ImageUrls)]);
                break;
            }
        }
    }
}
