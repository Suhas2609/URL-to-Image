using System.ComponentModel.DataAnnotations;

namespace VehicleImage.Api.Configuration;

public sealed class WorkbookCleaningOptions
{
    public const string SectionName = "WorkbookCleaning";

    [Range(1024, 524_288_000)]
    public long MaxUncompressedBytes { get; set; } = 52_428_800; // 50 MB

    [Range(1.0, 100.0)]
    public double MaxExpansionRatio { get; set; } = 20.0;

    [Range(1, 50_000)]
    public int MaxDataRowsPerWorkbook { get; set; } = 2000;

    [Range(1, 100)]
    public int SampleRowCount { get; set; } = 10;
}
