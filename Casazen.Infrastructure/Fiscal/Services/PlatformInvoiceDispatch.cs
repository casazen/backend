using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Microsoft.EntityFrameworkCore;
using static Casazen.Core.Services.PlatformInvoiceSdiStatuses;

namespace Casazen.Infrastructure.Services;

public sealed partial class PlatformInvoiceDispatch(AppDbContext db, PlatformBillingSettingsService settings, OpenapiSdiClient client,
    TimeProvider clock, OpenapiStorageClient? storage = null)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private IQueryable<PlatformInvoice> Bills => db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
    private IQueryable<PlatformInvoiceAttempt> Attempts => db.PlatformInvoiceAttempts.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAsync(Guid id, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.PlatformFiscalInvoice, id.ToString("N")));

    private async Task<(PlatformInvoice, PlatformInvoiceAttempt)> LoadAsync(Guid id, CancellationToken ct)
    {
        if (db.PlatformInvoices.Local.FindEntry(id) is { } tracked) tracked.State = EntityState.Detached;
        var bill = await Bills.SingleOrDefaultAsync(i => i.Id == id && i.ApprovedSandbox != null && i.ApprovedAt != null, ct)
            ?? throw Conflict();
        var attempt = await Attempts.Where(x => x.InvoiceId == id).OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct)
            ?? throw Conflict();
        await db.Entry(attempt).ReloadAsync(ct);
        return (bill, attempt);
    }

    private static DomainConflictException Conflict() => new("platform_dispatch_conflict", "PlatformDispatchConflict");

    public async Task RetryAsync(Guid id, string actor, CancellationToken ct)
    {
        await using var tx = await LockAsync(id, ct);
        var (bill, attempt) = await LoadAsync(id, ct);
        if (bill.SdiError == "openapi_invalid_xml" || bill.SdiStatus != Failed || bill.DispatchState != "failed" || attempt.TransmissionId != null || bill.SdiTransmissionId != null)
            throw Conflict();
        await EnsureEnabledAsync(bill, attempt, ct);
        bill.SdiStatus = attempt.Status = Ready;
        bill.DispatchState = "approved";
        bill.SdiStatusUpdatedAt = bill.ApprovedAt = Now;
        bill.ApprovedBy = actor;
        bill.SdiError = attempt.ErrorCode = null;
        PlatformInvoiceHistory.Append(bill, "retry", actor, Now);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private async Task<string> EnsureEnabledAsync(PlatformInvoice bill, PlatformInvoiceAttempt attempt, CancellationToken ct)
    {
        var setup = await settings.GetAsync(ct);
        var input = JsonSerializer.Deserialize<FatturaPaInput>(attempt.InputJson)!;
        if (attempt.XmlHash != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attempt.Xml)))
            || !setup.ChannelReady || !setup.Settings.Enabled || !setup.IssuerReady || setup.Sandbox != bill.ApprovedSandbox
            || (!setup.Sandbox && !setup.PreservationReady)
            || PlatformInvoiceXml.IssuerVat(setup.Settings.VatNumber) != input.Issuer.VatId?.Code
            || input.Number != bill.FiscalNumber || input.IssueDate != bill.FiscalDate || input.Total != bill.TotalAmount)
            throw Conflict();
        return await settings.TokenAsync(ct, setup.Settings.Version) ?? throw Conflict();
    }

    public async Task SendApprovedAsync(Guid id, CancellationToken ct)
    {
        string xml;
        bool sandbox;
        Guid attemptId;
        string token;
        // Openapi does not guarantee idempotency of POST. Commit the claim before sending.
        // On interruption the only automatic recovery is a lookup, never another submission.
        await using (var tx = await LockAsync(id, ct))
        {
            var (bill, attempt) = await LoadAsync(id, ct);
            if (bill.DispatchState != "approved" || bill.SdiStatus != Ready || bill.SdiTransmissionId != null
                || attempt.TransmissionId != null || attempt.Status != Ready || string.IsNullOrEmpty(bill.ApprovedBy))
                return;
            token = await EnsureEnabledAsync(bill, attempt, ct);
            xml = attempt.Xml;
            sandbox = bill.ApprovedSandbox!.Value;
            attemptId = attempt.Id;
            bill.DispatchState = "sending";
            bill.SdiStatusUpdatedAt = Now;
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }

        var validation = await client.ValidateAsync(token, sandbox, xml, CancellationToken.None);
        var result = !validation.Success ? validation with { Uncertain = false }
            : await client.SubmitAsync(token, sandbox, xml, CancellationToken.None);
        await using var finish = await LockAsync(id, CancellationToken.None);
        var (current, latest) = await LoadAsync(id, CancellationToken.None);
        if (latest.Id != attemptId || current.DispatchState != "sending") return;
        if (result.Success && result.Id is not null)
        {
            Link(current, latest, result.Id);
        }
        else
        {
            current.DispatchState = result.Uncertain ? "uncertain" : "failed";
            current.SdiStatus = latest.Status = Failed;
            current.SdiError = latest.ErrorCode = result.Error ?? "openapi_invalid_response";
            PlatformInvoiceHistory.Append(current, current.DispatchState, null, Now);
        }
        current.SdiStatusUpdatedAt = Now;
        await db.SaveChangesAsync(CancellationToken.None);
        if (finish is not null) await finish.CommitAsync(CancellationToken.None);
    }

    private void Link(PlatformInvoice bill, PlatformInvoiceAttempt attempt, string id)
    {
        bill.SdiStatus = attempt.Status = Submitted;
        bill.SdiTransmissionId = attempt.TransmissionId = id;
        bill.DispatchState = bill.ApprovedSandbox == true ? "sandbox" : "live";
        bill.SdiError = attempt.ErrorCode = null;
        attempt.SubmittedAt = Now;
        PlatformInvoiceHistory.Append(bill, "submitted", null, Now);
    }

    public async Task RefreshAsync(Guid id, CancellationToken ct)
    {
        var (snapshot, previous) = await LoadAsync(id, ct);
        var setup = await settings.GetAsync(ct);
        if (snapshot.ApprovedSandbox != setup.Sandbox || snapshot.FiscalNumber == null || snapshot.FiscalDate == null
            || await settings.TokenAsync(ct, setup.Settings.Version) is not { } token) throw Conflict();
        var lookup = snapshot.DispatchState is "uncertain" or "sending";
        if (snapshot.DispatchState == "sending" && snapshot.SdiStatusUpdatedAt > Now.AddMinutes(-3)) throw Conflict();
        if (!lookup && (snapshot.SdiStatus != Submitted || snapshot.SdiTransmissionId == null)) throw Conflict();
        var expected = JsonSerializer.Deserialize<FatturaPaInput>(previous.InputJson)!;
        var result = lookup
            ? await client.FindAsync(token, setup.Sandbox, expected.Transmitter.Code, expected.Number, expected.IssueDate, ct)
            : await client.StatusAsync(token, setup.Sandbox, snapshot.SdiTransmissionId!, ct);
        var terminal = (result.State, result.SdiStatus) switch
        {
            ("DONE", "DELIVERED" or "ACCEPTED" or "TERMS_EXPIRED") => Delivered,
            ("DONE", "NOT_DELIVERED") => "non_delivery",
            ("ERROR", "ERROR" or "REJECTED") => Rejected,
            _ => null,
        };
        var match = result.Success && result.Id is not null && Matches(expected, result);
        var download = match && (terminal is not null || lookup)
            ? await client.DownloadAsync(token, setup.Sandbox, result.Id!, ct) : null;
        var original = download is { Success: true, Xml: not null } && Matches(expected, download)
            && SameDocument(previous.Xml, download.Xml) ? download.Xml : null;
        await using var tx = await LockAsync(id, ct);
        var (bill, attempt) = await LoadAsync(id, ct);
        if (previous.Id != attempt.Id || bill.SdiStatus != snapshot.SdiStatus || bill.DispatchState != snapshot.DispatchState)
            return;
        bill.SdiStatusUpdatedAt = Now;
        if (!match || ((lookup || terminal != null) && original == null))
        {
            bill.SdiError = result.Error ?? download?.Error ?? "openapi_ambiguous";
            if (lookup)
            {
                if (bill.DispatchState != "uncertain") PlatformInvoiceHistory.Append(bill, "uncertain", null, Now);
                bill.DispatchState = "uncertain";
                bill.SdiStatus = attempt.Status = Failed;
            }
        }
        else
        {
            if (lookup) Link(bill, attempt, result.Id!);
            bill.SdiError = result.State == "ERROR" && terminal is null ? "openapi_unconfirmed" : null;
            if (original != null) attempt.TransmittedXml = original;
            if (terminal is not null)
            {
                bill.SdiStatus = attempt.Status = terminal == Rejected ? Rejected : Delivered;
                bill.DispatchState = terminal;
                bill.SdiError = attempt.ErrorCode = terminal == Rejected ? result.RejectCode ?? "sdi_rejected" : null;
                attempt.OutcomeAt = Now;
                attempt.SdiFileName = result.SdiFileName;
                attempt.SdiId = result.SdiId;
                bill.ReceiptMimeType = "application/json";
                bill.Receipt = attempt.OutcomeReport = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    provider = "Openapi",
                    sandbox = setup.Sandbox,
                    result.Id,
                    result.State,
                    result.SdiStatus,
                    result.SdiId,
                    result.SdiFileName,
                    result.RejectCode,
                    bill.FiscalNumber,
                    bill.FiscalDate,
                    attempt.Revision,
                    attempt.OutcomeAt,
                });
                PlatformInvoiceHistory.Append(bill, terminal, null, Now);
            }
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private static bool Matches(FatturaPaInput expected, OpenapiSdiResult result) =>
        (result.Number == null || result.Number == expected.Number)
        && (result.Day == null || result.Day == expected.IssueDate)
        && (result.Vat == null || result.Vat == expected.Transmitter.Code)
        && (result.Currency == null || result.Currency == expected.Currency)
        && (result.DocumentType == null || result.DocumentType == expected.DocumentTypeCode)
        && (result.Amount == null || result.Amount == expected.Total);

    private static bool SameDocument(string requested, string transmitted)
    {
        // Openapi replaces the transmitter and file sequence. Compare the fiscal parties, destination and body.
        static XElement[] Parts(string value)
        {
            var root = XElement.Parse(value.TrimStart('\uFEFF'));
            root.Elements(XName.Get("Signature", "http://www.w3.org/2000/09/xmldsig#")).Remove();
            foreach (var node in root.Descendants().Where(n => n.Name.LocalName is "IdTrasmittente" or "ProgressivoInvio").ToArray())
                node.Remove();
            return root.Elements().ToArray();
        }
        var a = Parts(requested);
        var b = Parts(transmitted);
        return a.Length > 1 && a.Length == b.Length && a.Zip(b).All(pair => XNode.DeepEquals(pair.First, pair.Second));
    }

    public async Task<byte[]> ReportAsync(Guid id, CancellationToken ct) =>
        await Bills.AsNoTracking().Where(b => b.Id == id).Select(b => b.Receipt).SingleOrDefaultAsync(ct) ?? throw Conflict();

    public async Task PreserveAsync(Guid id, SdiPreservationClient archive, CancellationToken ct)
    {
        if (!archive.IsConfigured) return;
        var setup = await settings.GetAsync(ct);
        if (setup.Sandbox || setup.Settings.Preservation != "external") return;
        await using var tx = await LockAsync(id, ct);
        var (bill, attempt) = await LoadAsync(id, ct);
        if (attempt.StorageId != null || attempt.StorageState is not (null or "failed") || bill.SdiPreservedAt != null
            || bill.ApprovedSandbox != false || bill.SdiStatus != Delivered || bill.SdiPreservationReceipt != null
            || bill.SdiTransmissionId is not { Length: > 0 } transmission || transmission != attempt.TransmissionId
            || attempt.Status != Delivered || attempt.TransmittedXml is not { Length: > 0 } xml
            || attempt.OutcomeReport is not { Length: > 0 } report) return;
        var input = JsonSerializer.Deserialize<FatturaPaInput>(attempt.InputJson)!;
        var document = new SdiDocumentSubmission(bill.OrgId, attempt.Id, attempt.IssuerProfileId, input.Transmitter.Code,
            input.Issuer.Denomination!, SdiFileNames.Of(input.Transmitter.CountryCode, input.Transmitter.Code, attempt.Id), xml);
        bill.SdiPreservationAttemptedAt = Now;
        var receipt = await archive.PreserveAsync(document, transmission, _ => Task.FromResult(report), ct);
        if (receipt is { Length: > 0 and <= 200 } && !string.IsNullOrWhiteSpace(receipt) && !receipt.Any(char.IsControl))
        {
            bill.SdiPreservationReceipt = receipt;
            bill.SdiPreservedAt = Now;
            PlatformInvoiceHistory.Append(bill, "preserved", null, Now);
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    public async Task RecordPreservationAsync(Guid id, string reference, string actor, CancellationToken ct)
    {
        await using var tx = await LockAsync(id, ct);
        var (bill, attempt) = await LoadAsync(id, ct);
        var setup = await settings.GetAsync(ct);
        if (setup.Sandbox || setup.Settings.Preservation == "openapi" || attempt.StorageId != null
            || attempt.StorageState is not (null or "failed") || bill.SdiPreservedAt != null
            || bill.ApprovedSandbox != false || bill.SdiStatus != Delivered || bill.SdiPreservationReceipt != null
            || string.IsNullOrWhiteSpace(reference) || reference.Length > 200 || reference.Any(char.IsControl))
            throw Conflict();
        bill.SdiPreservationReceipt = reference.Trim();
        bill.SdiPreservedAt = Now;
        bill.PreservationRecordedBy = actor;
        PlatformInvoiceHistory.Append(bill, "preserved", actor, Now);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }
}
