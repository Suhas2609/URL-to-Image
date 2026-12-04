namespace VehicleImage.Api.Models;

public sealed record IngressStreamItem(
    string FileName,
    string ContentType,
    long FileSize,
    string SourceKind,
    string? SourceReference,
    Stream Content
) : IDisposable, IAsyncDisposable
{
    public void Dispose() => Content.Dispose();

    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

public sealed record IngressBatchResult(
    Guid BatchId,
    IReadOnlyList<IngressStreamItem> WorkbookStreams,
    IReadOnlyList<IngressStreamItem> ImageStreams,
    IReadOnlyList<string> ExternalImageUrls,
    IReadOnlyList<string> SourceWarnings
) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        foreach (IngressStreamItem item in WorkbookStreams)
        {
            await item.DisposeAsync();
        }

        foreach (IngressStreamItem item in ImageStreams)
        {
            await item.DisposeAsync();
        }
    }
}
