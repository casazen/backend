using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Microsoft.EntityFrameworkCore;
using static Casazen.Core.Services.PlatformInvoiceSdiStatuses;

namespace Casazen.Infrastructure.Services;

public sealed record PlatformStorageView(
    string State, bool Sandbox, string? Error = null, string? Reference = null, DateTime? StoredAt = null);

public sealed partial class PlatformInvoiceDispatch
{
    public async Task<PlatformStorageView> StorageAsync(Guid id, CancellationToken ct)
    {
        var (bill, attempt) = await LoadAsync(id, ct);
        return StorageView(bill, attempt, await settings.GetAsync(ct));
    }

    private PlatformStorageView StorageView(PlatformInvoice bill, PlatformInvoiceAttempt attempt, PlatformSetup setup)
    {
        var sandbox = bill.ApprovedSandbox == true;
        if (attempt.StorageState == "stored" && attempt.StorageId != null && attempt.StorageReference != null && attempt.StoredAt != null)
            return new("stored", sandbox, Reference: attempt.StorageReference, StoredAt: attempt.StoredAt);
        if (bill.SdiPreservationReceipt != null || bill.SdiPreservedAt != null)
            return new("external", sandbox, Reference: bill.SdiPreservationReceipt, StoredAt: bill.SdiPreservedAt);
        if (setup.Sandbox != sandbox)
            return new("setup", sandbox, "environment_changed");

        var state = attempt.StorageState;
        if (state == "sending" && !(attempt.StorageStartedAt > Now.AddMinutes(-3)))
            return new("uncertain", sandbox, attempt.StorageError ?? "storage_uncertain");
        if (state is "sending" or "uncertain" or "pending" or "error")
            return new(state, sandbox, attempt.StorageError);
        if (attempt.StorageId != null || state is not (null or "failed"))
            return new("setup", sandbox, "storage_invalid_receipt");
        if (setup.Settings.Preservation != "openapi") return new("external", sandbox);
        if (storage == null || !setup.PreservationReady || !setup.IssuerReady)
            return new("setup", sandbox, setup.StorageCheck is null or "ok" ? null : setup.StorageCheck);
        if (ExpectedInput(bill, attempt, setup) == null)
            return new("setup", sandbox, "storage_document_mismatch");
        return new(state == "failed" ? "failed" : "ready", sandbox, attempt.StorageError);
    }

    private static bool DeliveredRevision(PlatformInvoice bill, PlatformInvoiceAttempt attempt) =>
        bill.DispatchState is Delivered or "non_delivery" && bill.SdiStatus == Delivered
        && attempt.Status == Delivered && attempt.InvoiceId == bill.Id && attempt.OrgId == bill.OrgId
        && bill.SdiTransmissionId is { Length: > 0 } && attempt.TransmissionId == bill.SdiTransmissionId;

    private static FatturaPaInput? ExpectedInput(PlatformInvoice bill, PlatformInvoiceAttempt attempt, PlatformSetup setup)
    {
        if (bill.ApprovedSandbox != setup.Sandbox || !DeliveredRevision(bill, attempt)
            || attempt.XmlHash != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attempt.Xml)))
            || PlatformInvoiceXml.IssuerVat(setup.Settings.VatNumber) is not { } vat)
            return null;
        try
        {
            var input = JsonSerializer.Deserialize<FatturaPaInput>(attempt.InputJson);
            return input?.Issuer?.VatId?.Code == vat && input.Transmitter?.Code == vat && input.Number == bill.FiscalNumber
                && input.IssueDate == bill.FiscalDate && input.Total == bill.TotalAmount ? input : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool OriginalMatches(PlatformInvoiceAttempt attempt, FatturaPaInput expected)
    {
        if (attempt.TransmittedXml is not { Length: > 0 } transmitted) return false;
        try
        {
            var original = OpenapiSdiClient.ReadInvoiceXml(transmitted);
            return original.Success && original.Vat == expected.Issuer.VatId?.Code && Matches(expected, original)
                && SameDocument(attempt.Xml, transmitted);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private async Task<string?> RecoverOriginalAsync(PlatformInvoice bill, PlatformInvoiceAttempt attempt,
        FatturaPaInput expected, string token, bool sandbox, CancellationToken ct)
    {
        if (attempt.SdiFileName == null || attempt.SdiId == null)
        {
            // Old revisions predate persistence of the SDI identifiers. Recover only from the linked outgoing invoice.
            var result = await client.StatusAsync(token, sandbox, attempt.TransmissionId!, ct);
            if (!result.Success) return result.Error ?? "storage_metadata_missing";
            if (result.SdiFileName == null || result.SdiId == null) return "storage_metadata_missing";
            if (result.Id != attempt.TransmissionId || result.State != "DONE"
                || (bill.DispatchState == "non_delivery" ? result.SdiStatus != "NOT_DELIVERED"
                    : result.SdiStatus is not ("DELIVERED" or "ACCEPTED" or "TERMS_EXPIRED"))
                || result.Vat != expected.Issuer.VatId?.Code || result.Number != expected.Number || result.Day != expected.IssueDate
                || !Matches(expected, result)
                || (attempt.SdiFileName != null && attempt.SdiFileName != result.SdiFileName)
                || (attempt.SdiId != null && attempt.SdiId != result.SdiId))
                return "storage_document_mismatch";
            attempt.SdiFileName = result.SdiFileName;
            attempt.SdiId = result.SdiId;
        }
        if (attempt.TransmittedXml == null)
        {
            var download = await client.DownloadAsync(token, sandbox, attempt.TransmissionId!, ct);
            if (!download.Success || download.Xml == null) return download.Error ?? "storage_metadata_missing";
            attempt.TransmittedXml = download.Xml;
            if (OriginalMatches(attempt, expected)) return null;
            attempt.TransmittedXml = null;
            return "storage_document_mismatch";
        }
        return OriginalMatches(attempt, expected) ? null : "storage_document_mismatch";
    }

    public async Task<PlatformStorageView> DepositAsync(Guid id, bool confirm, string actor, CancellationToken ct)
    {
        if (!confirm || string.IsNullOrWhiteSpace(actor) || storage == null
            || db.Database.CurrentTransaction != null || System.Transactions.Transaction.Current != null)
            throw Conflict();

        Guid attemptId;
        string token, original, fileName, sdiId;
        PlatformSetup setup;
        await using (var tx = await LockAsync(id, ct))
        {
            var (bill, attempt) = await LoadAsync(id, ct);
            setup = await settings.GetAsync(ct);
            if (attempt.StorageState is not (null or "failed") || attempt.StorageId != null
                || bill.SdiPreservationReceipt != null || bill.SdiPreservedAt != null
                || setup.Settings.Preservation != "openapi" || !setup.PreservationReady || !setup.IssuerReady)
                throw Conflict();
            var expected = ExpectedInput(bill, attempt, setup) ?? throw Conflict();
            token = await settings.TokenAsync(ct, setup.Settings.Version) ?? throw Conflict();
            var error = await RecoverOriginalAsync(bill, attempt, expected, token, setup.Sandbox, ct);
            if (error == null)
            {
                var check = await storage.CheckAsync(token, setup.Sandbox, setup.Settings.VatNumber, ct);
                if (!check.Success) error = check.Error ?? "storage_unavailable";
                else if (!OpenapiStorageClient.StorageCurrent(check.PaidUntil, clock.TodayInRomeAsDateOnly().Year))
                    error = "storage_credit";
            }

            // The import POST has no idempotency key. A committed claim is mandatory even if the request disconnects.
            if (await settings.TokenAsync(ct, setup.Settings.Version) != token) throw Conflict();
            attempt.StorageStartedAt = Now;
            attempt.StorageError = error;
            attempt.StorageState = error == null ? "sending" : "failed";
            PlatformInvoiceHistory.Append(bill, "storage_" + attempt.StorageState, actor, Now);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            if (error != null) return StorageView(bill, attempt, setup);

            attemptId = attempt.Id;
            original = attempt.TransmittedXml!;
            fileName = attempt.SdiFileName!;
            sdiId = attempt.SdiId!;
        }

        var result = await storage.ImportAsync(token, setup.Sandbox, original, fileName, sdiId, CancellationToken.None);
        await using var finish = await LockAsync(id, CancellationToken.None);
        var (current, latest) = await LoadAsync(id, CancellationToken.None);
        if (latest.Id != attemptId || !DeliveredRevision(current, latest) || current.ApprovedSandbox != setup.Sandbox)
            throw Conflict();
        if (latest.StorageState != "sending")
            return StorageView(current, latest, setup);
        if (result.Success && result.Id is { } storageId && await UniqueStorageIdAsync(storageId, latest.Id, CancellationToken.None))
        {
            latest.StorageId = storageId;
            latest.StorageState = "pending";
            latest.StorageError = null;
        }
        else
        {
            latest.StorageState = result.Success || result.Uncertain ? "uncertain" : "failed";
            latest.StorageError = result.Error ?? "storage_uncertain";
        }
        PlatformInvoiceHistory.Append(current, "storage_" + latest.StorageState, actor, Now);
        await db.SaveChangesAsync(CancellationToken.None);
        if (finish != null) await finish.CommitAsync(CancellationToken.None);
        return StorageView(current, latest, setup);
    }

    private async Task<bool> UniqueStorageIdAsync(string storageId, Guid attemptId, CancellationToken ct)
    {
        await using var claim = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PlatformFiscalInvoice, "storage:" + storageId));
        return !await Attempts.AnyAsync(x => x.Id != attemptId && x.StorageId == storageId, ct);
    }

    public async Task<PlatformStorageView> RefreshStorageAsync(Guid id, Guid? suppliedId, string actor, CancellationToken ct)
    {
        if (storage == null || string.IsNullOrWhiteSpace(actor)) throw Conflict();
        await using var tx = await LockAsync(id, ct);
        var (bill, attempt) = await LoadAsync(id, ct);
        var setup = await settings.GetAsync(ct);
        var current = StorageView(bill, attempt, setup);
        if (current.State == "stored") return current;
        var recover = current.State == "uncertain";
        if (recover ? suppliedId is null || suppliedId == Guid.Empty || attempt.StorageId != null
            : current.State is not ("pending" or "error") || suppliedId != null) throw Conflict();
        var storageId = recover ? suppliedId!.Value.ToString("D") : attempt.StorageId ?? throw Conflict();
        var expected = ExpectedInput(bill, attempt, setup) ?? throw Conflict();
        if (!OriginalMatches(attempt, expected) || attempt.SdiFileName == null || attempt.SdiId == null)
            throw Conflict();
        var token = await settings.TokenAsync(ct, setup.Settings.Version) ?? throw Conflict();
        var result = await storage.StatusAsync(token, setup.Sandbox, storageId, setup.Settings.VatNumber, attempt.SdiFileName, attempt.SdiId, ct);
        if (recover && result.Id == storageId)
        {
            // A manually supplied UUID must also resolve to the original XML before it can be linked.
            var verification = await storage.VerifyOriginalAsync(token, setup.Sandbox, storageId, attempt.TransmittedXml!, ct);
            if (!verification.Success) result = verification;
            else if (!await UniqueStorageIdAsync(storageId, attempt.Id, ct)) result = new(false, "storage_mismatch");
        }

        if (result.Id != storageId || result.Status is not ("stored" or "pending" or "error"))
            attempt.StorageError = result.Error ?? "storage_invalid_receipt";
        else
        {
            var oldState = attempt.StorageState;
            attempt.StorageId = storageId;
            attempt.StorageState = result.Status;
            attempt.StorageError = result.Error;
            if (result.Status == "stored")
            {
                if (!result.Success || string.IsNullOrWhiteSpace(result.Reference) || result.Reference.Length > 200
                    || result.Reference.Any(char.IsControl) || result.StoredAt == null) throw Conflict();
                attempt.StorageReference = result.Reference;
                attempt.StoredAt = result.StoredAt;
                if (!setup.Sandbox)
                {
                    bill.SdiPreservationReceipt = result.Reference;
                    bill.SdiPreservedAt = result.StoredAt;
                    bill.PreservationRecordedBy = actor;
                }
            }
            if (oldState != attempt.StorageState) PlatformInvoiceHistory.Append(bill, "storage_" + attempt.StorageState, actor, Now);
        }
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        return StorageView(bill, attempt, setup);
    }
}
