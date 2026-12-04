namespace VehicleImage.Api.Models;

public sealed record CleanedWorkbookDto(
    string SourceName,
    string WorksheetName,
    List<string> Headers,
    int TotalDataRows,
    List<Dictionary<string, string>> AllCleanedRows,
    List<Dictionary<string, string>> SampleRows
);

public sealed record CleanedWorkbookBatchResult(
    Guid BatchId,
    IReadOnlyList<CleanedWorkbookDto> Workbooks,
    IReadOnlyList<IngressStreamItem> ImageStreams,
    IReadOnlyList<string> ExternalImageUrls,
    IReadOnlyList<string> SourceWarnings
) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        foreach (IngressStreamItem item in ImageStreams)
        {
            await item.DisposeAsync();
        }
    }
}
