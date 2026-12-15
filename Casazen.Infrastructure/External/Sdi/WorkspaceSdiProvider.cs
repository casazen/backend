using System.Transactions;
using System.Xml;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.External.Sdi;

public sealed class WorkspaceSdiProvider(IServiceScopeFactory scopes, ISdiEInvoiceProvider legacy) : IWorkspaceSdiProvider
{
    private const string Prefix = "openapi:";
    private static readonly SdiSubmissionResult Uncertain = SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderError, "openapi_uncertain");

    // Synchronous configuration describes the historical channel only. New submissions require
    // an issuer-specific permit in addition to the workspace-level readiness check.
    public ISdiEInvoiceProvider Legacy => legacy;
    public bool IsConfigured => legacy.IsConfigured;
    public bool RequiresPlatformInvoiceXml => legacy.RequiresPlatformInvoiceXml;
    public string Name => legacy.Name;
    public bool IsPreservationConfigured => legacy.IsPreservationConfigured;

    public Task<SdiSubmissionResult> SubmitAsync(PlatformInvoice invoice, Org org, CancellationToken cancellationToken = default) =>
        legacy.SubmitAsync(invoice, org, cancellationToken);

    public Task<IReadOnlyList<SdiNotification>> ReadNotificationAsync(string payload, CancellationToken cancellationToken = default) =>
        legacy.ReadNotificationAsync(payload, cancellationToken);

    public Task<string?> PreserveAsync(SdiDocumentSubmission submission, string transmissionId, CancellationToken ct = default) =>
        transmissionId.StartsWith(Prefix, StringComparison.Ordinal)
            ? Task.FromResult<string?>(null)
            : legacy.PreserveAsync(submission, transmissionId, ct);

    public async Task<bool> ReadyAsync(Guid orgId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceSdiAccess>().ReadyAsync(orgId, ct);
    }

    public async Task<SdiSubmissionResult> SubmitDocumentAsync(SdiDocumentSubmission submission, CancellationToken cancellationToken = default)
    {
        if (submission.DocumentId == Guid.Empty || submission.OrgId == Guid.Empty || submission.IssuerProfileId == Guid.Empty
            || PlatformInvoiceXml.IssuerVat(submission.IssuerFiscalId) is not { } vat)
            return SdiSubmissionResult.Failure(SdiSubmissionErrors.NotSupported);

        OpenapiSdiResult source;
        try
        {
            source = OpenapiSdiClient.ReadInvoiceXml(submission.Xml);
        }
        catch (XmlException)
        {
            return SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderRefused, "openapi_invalid_xml");
        }
        if (!source.Success || source.Vat != vat || source.XmlHash is null || source.DocumentType is not ("TD01" or "TD04" or "TD17"))
            return SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderRefused, "openapi_invalid_xml");

        // The caller holds its own transaction while writing the fiscal document. A local rollback
        // cannot undo an external POST, so persist the claim first on an independent connection.
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IBackgroundTenantScope>().EnterOrg(submission.OrgId);
        var db = services.GetRequiredService<AppDbContext>();
        var access = services.GetRequiredService<IWorkspaceSdiAccess>();
        var client = services.GetRequiredService<OpenapiSdiClient>();
        var clock = services.GetRequiredService<TimeProvider>();
        var hash = WorkspaceSdiAccess.VatHash(vat);
        var ct = cancellationToken;
        WorkspaceSdiPermit? permit;
        var recover = false;
        await using (var tx = await LockAsync(db, submission.DocumentId, ct))
        {
            // Document IDs are globally unique. A collision never grants access to the first tenant's operation.
            var operation = await db.WorkspaceSdiOperations.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .SingleOrDefaultAsync(x => x.DocumentId == submission.DocumentId, ct);
            if (operation is not null && (operation.OrgId != submission.OrgId || operation.IssuerProfileId != submission.IssuerProfileId
                || operation.Sandbox != access.Sandbox || operation.VatHash != hash
                || (operation.Status != "failed" && operation.XmlHash != source.XmlHash)))
                return SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderRefused, "openapi_document_mismatch");

            if (operation is { Status: "accepted", ProviderId: not null })
                return Accepted(operation);

            if (operation is { Status: "sending" } && operation.UpdatedAt > clock.GetUtcNow().UtcDateTime.AddMinutes(-3))
                return Uncertain;
            if (operation is { Status: "sending" or "uncertain" })
            {
                recover = true;
                permit = await access.PollAsync(operation.Sandbox, ct);
                if (permit is null || permit.Sandbox != operation.Sandbox) return Uncertain;
            }
            else
            {
                if (operation is not null && (operation.Status != "failed" || operation.ProviderId is not null))
                    return Uncertain;
                permit = await access.PermitAsync(submission, ct);
                if (permit is null || permit.Sandbox != access.Sandbox)
                    return SdiSubmissionResult.Failure(SdiSubmissionErrors.IssuerPending);
                if (!await access.ReserveAsync(submission, ct))
                    return SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderRefused, "quota_exhausted");

                var now = clock.GetUtcNow().UtcDateTime;
                if (operation is null)
                {
                    operation = new WorkspaceSdiOperation
                    {
                        DocumentId = submission.DocumentId,
                        OrgId = submission.OrgId,
                        IssuerProfileId = submission.IssuerProfileId,
                        VatHash = hash,
                        Sandbox = permit.Sandbox,
                        Status = "sending",
                        XmlHash = source.XmlHash,
                    };
                    db.WorkspaceSdiOperations.Add(operation);
                }
                operation.XmlHash = source.XmlHash;
                operation.Status = "sending";
                operation.CreatedAt = operation.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
            }
        }

        // A disconnect must not interrupt the bounded request and its final write after the claim.
        var result = recover ? await ReconcileAsync(client, permit, source, ct) : await TransmitAsync(client, permit, submission.Xml);
        if (recover && !result.Success) return Uncertain;
        db.ChangeTracker.Clear();
        await using var finish = await LockAsync(db, submission.DocumentId, CancellationToken.None);
        var saved = await db.WorkspaceSdiOperations.SingleAsync(x => x.DocumentId == submission.DocumentId && x.OrgId == submission.OrgId, CancellationToken.None);
        if (saved.Status == "accepted" && saved.ProviderId is not null) return Accepted(saved);
        if (saved.XmlHash != source.XmlHash || saved.Status is not ("sending" or "uncertain")) return Uncertain;

        if (result.Success && !await MatchesAsync(db, saved, source, result))
            result = new(false, "openapi_ambiguous", true);
        saved.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        if (result.Success && result.Id is not null)
        {
            saved.Status = "accepted";
            saved.ProviderId = result.Id;
        }
        else
        {
            saved.Status = result.Uncertain ? "uncertain" : "failed";
        }
        await db.SaveChangesAsync(CancellationToken.None);
        if (finish is not null) await finish.CommitAsync(CancellationToken.None);
        if (saved.Status == "accepted") return Accepted(saved);
        if (result.Uncertain) return Uncertain;
        return SdiSubmissionResult.Failure(result.Error == "openapi_invalid_xml"
            ? SdiSubmissionErrors.ProviderRefused : SdiSubmissionErrors.ProviderError, result.Error);
    }

    private static Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.WorkspaceSdiOperation, id.ToString("N")));

    private static async Task<bool> MatchesAsync(AppDbContext db, WorkspaceSdiOperation op, OpenapiSdiResult source, OpenapiSdiResult result)
    {
        if (result.Id is null || (result.Number != null && result.Number != source.Number)
            || (result.Vat != null && result.Vat != source.Vat) || (result.Day != null && result.Day != source.Day)
            || (result.Currency != null && result.Currency != source.Currency)
            || (result.DocumentType != null && result.DocumentType != source.DocumentType))
            return false;

        // A lookup can return another revision of this invoice. Never link its provider ID twice,
        // even when different tenants race to reconcile documents for the same VAT number.
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, CancellationToken.None,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiOperation, $"provider:{op.Sandbox}:{result.Id}"));
        return !await db.WorkspaceSdiOperations.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AnyAsync(x => x.Sandbox == op.Sandbox && x.ProviderId == result.Id && x.DocumentId != op.DocumentId, CancellationToken.None);
    }

    private static SdiSubmissionResult Accepted(WorkspaceSdiOperation op) =>
        SdiSubmissionResult.Success($"{Prefix}{op.OrgId:N}:{op.DocumentId:N}:{op.ProviderId}");

    private static async Task<OpenapiSdiResult> TransmitAsync(OpenapiSdiClient client, WorkspaceSdiPermit permit, string xml)
    {
        var validation = await client.ValidateAsync(permit.Token, permit.Sandbox, xml, CancellationToken.None);
        return validation.Success ? await client.SubmitAsync(permit.Token, permit.Sandbox, xml, CancellationToken.None) : validation;
    }

    private static async Task<OpenapiSdiResult> ReconcileAsync(
        OpenapiSdiClient client, WorkspaceSdiPermit permit, OpenapiSdiResult source, CancellationToken ct)
    {
        var found = await client.FindAsync(permit.Token, permit.Sandbox, source.Vat!, source.Number!, source.Day!.Value, ct);
        if (!found.Success || found.Id is null) return found;
        var original = await client.DownloadAsync(permit.Token, permit.Sandbox, found.Id, ct);
        return original.Success && original.XmlHash == source.XmlHash ? found : new(false, "openapi_ambiguous", true);
    }

    public async Task<SdiStatusResult> GetStatusAsync(string transmissionId, CancellationToken cancellationToken = default)
    {
        if (!transmissionId.StartsWith(Prefix, StringComparison.Ordinal))
            return legacy.IsConfigured
                ? await legacy.GetStatusAsync(transmissionId, cancellationToken)
                : new(SdiOutcomeKind.Submitted);

        var fields = transmissionId.Split(':');
        if (fields.Length != 4 || !Guid.TryParseExact(fields[1], "N", out var orgId) || orgId == Guid.Empty
            || !Guid.TryParseExact(fields[2], "N", out var documentId))
            throw new SdiProviderException("transmission", 400);

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var db = services.GetRequiredService<AppDbContext>();
        var access = services.GetRequiredService<IWorkspaceSdiAccess>();
        var ct = cancellationToken;
        var operation = await db.WorkspaceSdiOperations.AsNoTracking().SingleOrDefaultAsync(op =>
            op.DocumentId == documentId && op.OrgId == orgId && op.ProviderId == fields[3] && op.Status == "accepted", ct);
        if (operation is null || operation.Sandbox != access.Sandbox) throw new SdiProviderException("transmission", 404);

        var permit = await access.PollAsync(operation.Sandbox, ct);
        if (permit is null || permit.Sandbox != operation.Sandbox) throw new SdiProviderException("channel", 503);
        var client = services.GetRequiredService<OpenapiSdiClient>();
        var result = await client.StatusAsync(permit.Token, permit.Sandbox, operation.ProviderId!, ct);
        if (!result.Success || (result.Vat != null && operation.VatHash != WorkspaceSdiAccess.VatHash(result.Vat)))
            throw new SdiProviderException("status", 502);

        var outcome = (result.State, result.SdiStatus) switch
        {
            ("DONE", "DELIVERED" or "ACCEPTED" or "TERMS_EXPIRED" or "NOT_DELIVERED") => SdiOutcomeKind.Delivered,
            ("ERROR", "ERROR" or "REJECTED") => SdiOutcomeKind.Rejected,
            _ => SdiOutcomeKind.Submitted,
        };
        if (outcome == SdiOutcomeKind.Submitted) return new(outcome);

        var original = await client.DownloadAsync(permit.Token, permit.Sandbox, operation.ProviderId!, ct);
        if (!original.Success || original.XmlHash != operation.XmlHash) throw new SdiProviderException("invoice", 502);
        return new(outcome, result.RejectCode);
    }
}
