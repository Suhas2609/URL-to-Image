using Microsoft.AspNetCore.Http;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public interface IIngressSourceResolver
{
    Task<IngressBatchResult> ResolveAsync(
        IReadOnlyList<IFormFile>? files,
        IReadOnlyList<string>? sourceUrls,
        CancellationToken cancellationToken = default);
}
