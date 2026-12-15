using Casazen.Core.Entities;

namespace Casazen.Core.Services;

public interface IOwnerPayoutSlipService
{
    Task<OwnerPayoutSlipFile> RenderForOwnerAsync(OwnerStatementVersion publishedVersion, Guid payoutId, string language, CancellationToken ct = default);

    Task<OwnerPayoutSlipFile> RenderAsync(Guid orgId, Guid payoutId, string language, CancellationToken ct = default);
}

public sealed record OwnerPayoutSlipFile(string FileName, byte[] Content);
