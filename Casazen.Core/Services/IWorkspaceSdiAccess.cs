namespace Casazen.Core.Services;

public sealed record WorkspaceSdiPermit(string Token, bool Sandbox)
{
    public override string ToString() => nameof(WorkspaceSdiPermit);
}

public interface IWorkspaceSdiAccess
{
    bool Sandbox { get; }
    Task<FatturaPaParty?> ThirdPartyAsync(CancellationToken ct);
    Task<bool> IsIssuerActiveAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct);
    Task<bool> ReadyAsync(Guid orgId, CancellationToken ct);
    Task<bool> HasQuotaAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct) => Task.FromResult(false);
    Task<WorkspaceSdiPermit?> PermitAsync(SdiDocumentSubmission submission, CancellationToken ct);
    Task<WorkspaceSdiPermit?> PollAsync(bool sandbox, CancellationToken ct);
    Task<bool> ReserveAsync(SdiDocumentSubmission submission, CancellationToken ct);
}
