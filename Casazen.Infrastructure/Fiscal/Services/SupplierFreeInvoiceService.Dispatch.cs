using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.External.Sdi;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class SupplierFreeInvoiceService
{
    /// <summary>Always reuse the confirmed file and attempt ID, including after a timeout or interrupted local commit.</summary>
    public async Task ProcessAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        var document = await Documents(orgId).SingleOrDefaultAsync(d => d.Id == id, ct);
        if (document is null || document.NextAttemptAt is null || document.NextAttemptAt > Now) return;
        var history = History(document);
        var revision = history[^1];
        try
        {
            history[^1] = document.Status switch
            {
                "pending" => await SubmitAsync(document, revision, ct),
                "submitted" => await PollAsync(document, revision, ct),
                _ => revision,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or SdiProviderException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            history[^1] = revision with { ErrorCode = "channel_unavailable" };
        }
        document.NextAttemptAt = document.Status switch
        {
            "pending" => Now.AddMinutes(10),
            "submitted" => Now.AddMinutes(5),
            _ => null,
        };
        Store(document, history);
        await db.SaveChangesAsync(ct);
    }

    private async Task<Revision> SubmitAsync(SupplierFreeInvoice document, Revision revision, CancellationToken ct)
    {
        var grant = await delegation.GetAsync(document.OrgId, ct);
        if (!grant.CanSubmit || grant.GrantedAt != revision.GrantedAt || revision.Sandbox != access.Sandbox
            || !await access.IsIssuerActiveAsync(document.OrgId, revision.ProfileId, ct))
            return revision with { ErrorCode = "authorization_expired" };
        if (await access.ThirdPartyAsync(ct) != revision.Input.ThirdPartyIssuer || !await channel.WorkspaceReadyAsync(document.OrgId, ct))
            return revision with { ErrorCode = "sdi_unavailable" };

        var answer = await channel.SubmitDocumentAsync(Submission(document.OrgId, revision), ct);
        if (!answer.Accepted || string.IsNullOrWhiteSpace(answer.TransmissionId))
        {
            // An uncertain outcome must never release the document for editing or obtain a new attempt ID.
            if (answer.Error == SdiSubmissionErrors.ProviderRefused && answer.Detail is null or "openapi_invalid_xml")
                document.Status = "blocked";
            return revision with { ErrorCode = answer.Detail == "quota_exhausted" ? "sdi_quota_exhausted" : answer.Error ?? "sdi_unavailable" };
        }
        document.Status = "submitted";
        return revision with { TransmissionId = answer.TransmissionId, ErrorCode = null };
    }

    private async Task<Revision> PollAsync(SupplierFreeInvoice document, Revision revision, CancellationToken ct)
    {
        // Expiration prevents new submissions, but must not hide an outcome for a file already transmitted.
        if (!channel.CanPollWorkspace() || revision.Sandbox != access.Sandbox)
            return revision with { ErrorCode = "sdi_unavailable" };
        var result = await channel.GetStatusAsync(revision.TransmissionId!, ct);
        if (result.Status == SdiOutcomeKind.Rejected)
        {
            document.Status = "rejected";
            return revision with { ErrorCode = result.ErrorCode ?? "sdi_rejected" };
        }
        if (result.Status == SdiOutcomeKind.Delivered)
        {
            document.Status = string.IsNullOrWhiteSpace(result.PreservationReceipt) ? "delivered" : "preserved";
            return revision with { ErrorCode = null, PreservationReceipt = result.PreservationReceipt };
        }
        return revision with { ErrorCode = null };
    }
}
