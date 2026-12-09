namespace Casazen.Core.Services;

public interface IOwnerPayoutSlipService
{
    Task<OwnerPayoutSlipFile> RenderAsync(Guid orgId, Guid payoutId, string language, CancellationToken ct = default);
}

public sealed record OwnerPayoutSlipFile(string FileName, byte[] Content);
