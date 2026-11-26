using System.ComponentModel.DataAnnotations;

namespace VehicleImage.Api.DTOs.Vehicles;

public sealed class CreateVehicleRequest : IValidatableObject
{
    public const int MaxSourceUrls = 10;

    [Required(AllowEmptyStrings = false)]
    [StringLength(100, MinimumLength = 1)]
    public string Make { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    [StringLength(100, MinimumLength = 1)]
    public string Model { get; set; } = string.Empty;

    [StringLength(150)]
    public string? Variant { get; set; }

    [Required]
    public int Year { get; set; }

    [StringLength(2048)]
    public string? ImageUrl { get; set; }

    public IReadOnlyList<string>? ImageUrls { get; set; }

    public IReadOnlyList<string> GetNormalizedSourceUrls() =>
        NormalizeSourceUrls(ImageUrl, ImageUrls);

    public static IReadOnlyList<string> NormalizeSourceUrls(string? singleUrl, IReadOnlyList<string>? multipleUrls)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        if (!string.IsNullOrWhiteSpace(singleUrl))
        {
            string trimmed = singleUrl.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        if (multipleUrls is not null)
        {
            foreach (string? raw in multipleUrls)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string trimmed = raw.Trim();
                if (seen.Add(trimmed))
                {
                    result.Add(trimmed);
                }
            }
        }

        return result;
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        int maxYear = DateTime.UtcNow.Year + 1;
        if (Year < 1886 || Year > maxYear)
        {
            yield return new ValidationResult(
                $"Year must be between 1886 and {maxYear}.",
                [nameof(Year)]);
        }

        IReadOnlyList<string> urls = GetNormalizedSourceUrls();
        if (urls.Count == 0)
        {
            yield return new ValidationResult(
                "At least one image URL is required (ImageUrl or ImageUrls).",
                [nameof(ImageUrl), nameof(ImageUrls)]);
        }
        else if (urls.Count > MaxSourceUrls)
        {
            yield return new ValidationResult(
                $"A maximum of {MaxSourceUrls} source URLs may be submitted per request.",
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
