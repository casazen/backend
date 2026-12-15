using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IFiscalDocumentSdiService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>One document at a time.</b> A submission, an outcome and a declaration of the same document run under the transaction-scoped advisory lock
/// <see cref="PostgresAdvisoryLocks.Scope.FiscalDocumentSdi"/> of the document, so a double click, the webhook and the poll job never submit it twice or apply two outcomes at once; the state
/// is read again under the lock. The submission holds it across the call to the provider (the checkout of the plans does the same with Stripe).</item>
/// <item><b>The provider's answer is all there is.</b> «Submitted» needs an accepted answer with the id of the submission; a refusal keeps the document <c>to_send</c> with the code of the
/// refusal (<see cref="SdiSubmissionErrors"/>) and a short cleaned note, never the file. A failure of the transport is the adapter's refusal <c>provider_error</c>; any other exception is
/// not caught here.</item>
/// <item><b>Logs</b> carry ids, states and codes: never the XML, a name, a fiscal id or the text of a notification.</item>
/// </list>
/// </remarks>
public sealed class FiscalDocumentSdiService(
    AppDbContext db,
    ISdiEInvoiceProvider provider,
    IDomainEventRecorder events,
    TimeProvider timeProvider,
    ILogger<FiscalDocumentSdiService> logger,
    IFeatureFlags? featureFlags = null,
    IFiscalDelegationService? delegation = null,
    IWorkspaceSdiAccess? workspaceSdi = null,
    IConfiguration? configuration = null) : IFiscalDocumentSdiService
{
    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<FiscalDocumentSdiState?> GetStateAsync(Guid documentId, CancellationToken ct = default)
    {
        var document = await db.FiscalDocuments
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new
            {
                d.OrgId,
                d.IssuerProfileId,
                d.SdiDelegationGrantedAt,
                d.SdiPreservationReceipt,
                d.SdiPreservedAt,
                State = new StateSource(d.OrgId, d.Source, d.Status, d.Purpose, d.SdiStatus, d.SdiErrorCode, d.SdiErrorDetail, d.SdiStatusUpdatedAt, false),
            })
            .FirstOrDefaultAsync(ct);
        if (document is null)
            return null;
        var state = await StateOfAsync(documentId, document.State with { Credited = await HasIssuedCreditNoteAsync(documentId, ct) }, ct);
        var pending = state.CanDeclare && await HasReservationAsync(document.OrgId, documentId, ct);
        return state with
        {
            // Retrying a pending operation reconciles its receipt, without spending another credit.
            CanSubmit = state.CanSubmit && state.ProviderConfigured && document.IssuerProfileId is Guid issuerId
                && await MandateValidAsync(document.OrgId, issuerId, document.SdiDelegationGrantedAt, ct)
                && (workspaceSdi is null || pending || await workspaceSdi.HasQuotaAsync(document.OrgId, issuerId, ct)),
            CanDeclare = state.CanDeclare && !pending,
            PreservationReceipt = document.SdiPreservationReceipt,
            PreservedAt = document.SdiPreservedAt,
        };
    }

    private Task<bool> HasReservationAsync(Guid orgId, Guid documentId, CancellationToken ct) =>
        db.WorkspaceSdiOperations.AsNoTracking().AnyAsync(x =>
            x.OrgId == orgId && x.DocumentId == documentId && x.Status != "failed", ct);

    private async Task<bool> MandateValidAsync(Guid orgId, Guid? issuerProfileId, DateTime? grantAtIssue, CancellationToken ct,
        bool requireWorkspace = true)
    {
        if (grantAtIssue is null || issuerProfileId is not Guid issuerId || delegation is null)
            return false;
        var current = await delegation.GetIssuerAsync(orgId, issuerId, ct);
        if (!current.CanSubmit || current.GrantedAt != grantAtIssue)
            return false;
        if (!requireWorkspace)
            return true;
        return workspaceSdi is null
            ? provider is not IWorkspaceSdiProvider
            : await workspaceSdi.IsIssuerActiveAsync(orgId, issuerId, ct);
    }

    public async Task<SdiSubmitResult> SubmitAsync(Guid documentId, CancellationToken ct = default)
    {
        var head = await db.FiscalDocuments
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.OrgId, d.Source, d.Status, d.SdiStatus })
            .FirstOrDefaultAsync(ct)
            ?? throw NotFound(documentId);
        RequireElectronic(head.Source, head.Status, head.SdiStatus);

        switch (await ChannelOfAsync(head.OrgId, ct))
        {
            case Channel.Closed:
                logger.LogInformation("SDI submission of document {DocumentId}: no provider is configured, nothing is sent", documentId);
                return new SdiSubmitResult(SdiSubmitOutcome.NotConfigured, head.SdiStatus);
            case Channel.OrgOwn:
                logger.LogInformation("SDI submission of document {DocumentId}: org {OrgId} sends with its own channel, nothing is sent", documentId, head.OrgId);
                return new SdiSubmitResult(SdiSubmitOutcome.OwnChannel, head.SdiStatus);
        }

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.FiscalDocumentSdi, LockKey(documentId)));

        var document = await db.FiscalDocuments.FirstOrDefaultAsync(d => d.Id == documentId, ct) ?? throw NotFound(documentId);
        RequireElectronic(document.Source, document.Status, document.SdiStatus);
        if (document.SdiStatus == FiscalDocumentSdiStatuses.Submitted)
            return new SdiSubmitResult(SdiSubmitOutcome.AlreadySubmitted, document.SdiStatus);
        if (document.SdiStatus != FiscalDocumentSdiStatuses.ToSend)
            throw new DomainConflictException(FiscalDocumentSdiErrors.NotToSend, FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.NotToSend));

        if (!await MandateValidAsync(document.OrgId, document.IssuerProfileId, document.SdiDelegationGrantedAt, ct)
            || !await ChannelIsOpenAsync(document.OrgId, ct))
            throw new DomainRuleException("fiscal_delegation_required", "FiscalDelegationRequired");
        var submission = BuildSubmission(document);
        var quota = provider is IWorkspaceSdiProvider ? null
            : await SdiDocumentQuota.BeforeSubmissionAsync(db, configuration, submission, UtcNow, ct);
        var answer = await provider.SubmitDocumentAsync(submission, ct);

        var now = UtcNow;
        if (answer.Accepted && !string.IsNullOrWhiteSpace(answer.TransmissionId))
        {
            document.SdiStatus = FiscalDocumentSdiStatuses.Submitted;
            document.SdiTransmissionId = Truncate(answer.TransmissionId.Trim(), FiscalDocument.SdiTransmissionIdMaxLength);
            document.SdiErrorCode = null;
            document.SdiErrorDetail = null;
            document.SdiStatusUpdatedAt = now;
            document.UpdatedAt = now;
            CountAttempt(document, now, errorCode: null);
            await db.SaveChangesAsync(ct);
            if (quota is not null)
                await SdiDocumentQuota.RecordSendAsync(db, quota, ct);
            // Workspace Openapi operations have already reserved a subscription credit.
            else if (provider is not IWorkspaceSdiProvider && featureFlags?.IsEnabled(FeatureFlags.SdiSendMetering) == true)
                await SdiSendUsage.RecordAsync(db, document.OrgId, document.Id, now, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);

            logger.LogInformation("Fiscal document {DocumentId} of org {OrgId} submitted to the SDI", document.Id, document.OrgId);
            return new SdiSubmitResult(SdiSubmitOutcome.Submitted, document.SdiStatus);
        }

        var code = CodeOfRefusal(answer);
        document.SdiErrorCode = code;
        document.SdiErrorDetail = SdiRejectionReasons.Clean(answer.Detail);
        document.UpdatedAt = now;
        CountAttempt(document, now, code);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        logger.LogWarning("The SDI submission of fiscal document {DocumentId} of org {OrgId} was refused ({Code}): it stays to send", document.Id, document.OrgId, code);
        return new SdiSubmitResult(SdiSubmitOutcome.Refused, document.SdiStatus, code);
    }

    public async Task<SdiRecordResult> RecordOutcomeAsync(Guid documentId, SdiOutcome outcome, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.FiscalDocumentSdi, LockKey(documentId)));
        var document = await db.FiscalDocuments.FirstOrDefaultAsync(d => d.Id == documentId, ct) ?? throw NotFound(documentId);
        RequireElectronic(document.Source, document.Status, document.SdiStatus);

        var result = Apply(document, outcome);
        if (outcome.Kind == SdiOutcomeKind.Delivered && document.SdiStatus == FiscalDocumentSdiStatuses.Delivered
            && document.SdiPreservationReceipt is null && document.SdiTransmissionId is not null
            && IsReceipt(outcome.PreservationReceipt)
            && await MandateValidAsync(document.OrgId, document.IssuerProfileId, document.SdiDelegationGrantedAt, ct, requireWorkspace: false)
            && await UsesCasaZenChannelAsync(document.OrgId, ct))
        {
            document.SdiPreservationReceipt = outcome.PreservationReceipt;
            document.SdiPreservedAt = document.UpdatedAt = UtcNow;
            result = SdiRecordResult.Recorded;
        }
        if (result == SdiRecordResult.Recorded)
            await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return result;
    }

    public async Task<FiscalDocumentSdiState> DeclareManuallyAsync(Guid documentId, SdiDeclaration declaration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.FiscalDocumentSdi, LockKey(documentId)));
        var document = await db.FiscalDocuments.FirstOrDefaultAsync(d => d.Id == documentId, ct) ?? throw NotFound(documentId);
        RequireElectronic(document.Source, document.Status, document.SdiStatus);
        var today = timeProvider.TodayInRomeAsDateOnly();
        var invalid = InvalidFieldsOf(declaration, document, today);
        if (invalid.Count > 0)
        {
            throw new DomainRuleException(FiscalDocumentSdiErrors.DeclarationInvalid, FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.DeclarationInvalid))
            {
                Extensions = new Dictionary<string, object?> { ["fields"] = invalid },
            };
        }

        if (await HasReservationAsync(document.OrgId, document.Id, ct))
            throw new DomainConflictException(FiscalDocumentSdiErrors.NotToSend, FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.NotToSend));

        if (declaration.Kind == SdiDeclarationKind.Rejected)
        {
            // The same path as the provider's answers: the state, the event and the idempotence are one. Only a document the provider has no say on is declared rejected.
            RequireNotWithTheProvider(document);
            Apply(document, new SdiOutcome(SdiOutcomeKind.Rejected, declaration.ErrorCode, declaration.ErrorText));
        }
        else
        {
            RequireNotWithTheProvider(document);
            if (document.SdiStatus is FiscalDocumentSdiStatuses.Delivered or FiscalDocumentSdiStatuses.Rejected)
                throw StateFinal();

            document.SdiStatus = FiscalDocumentSdiStatuses.ManualDeclared;
            document.SdiTransmissionId = Truncate(declaration.Reference!.Trim(), FiscalDocument.SdiTransmissionIdMaxLength);
            document.SdiErrorCode = null;
            document.SdiErrorDetail = null;
            document.SdiStatusUpdatedAt = RomeCalendar.StartOfDayUtc(declaration.Date!.Value);
            document.UpdatedAt = UtcNow;
            logger.LogInformation("Fiscal document {DocumentId} of org {OrgId} declared sent by hand", document.Id, document.OrgId);
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        var credited = await HasIssuedCreditNoteAsync(document.Id, ct);
        return await StateOfAsync(
            document.Id,
            new StateSource(document.OrgId, document.Source, document.Status, document.Purpose, document.SdiStatus, document.SdiErrorCode, document.SdiErrorDetail, document.SdiStatusUpdatedAt, credited),
            ct);
    }

    public async Task<IReadOnlyList<SdiSubmittedDocument>> SubmittedDocumentsAsync(int limit, CancellationToken ct = default) =>
        await db.FiscalDocuments
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(d => d.Source == FiscalDocumentSource.CasaZen
                        && d.Status == FiscalDocumentStatus.Issued
                        && d.SdiStatus == FiscalDocumentSdiStatuses.Submitted
                        && d.SdiTransmissionId != null)
            .OrderBy(d => d.SdiStatusUpdatedAt)
            .ThenBy(d => d.Id)
            .Take(Math.Max(1, limit))
            .Select(d => new SdiSubmittedDocument(d.OrgId, d.Id, d.SdiTransmissionId!))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<SdiSubmittedDocument>> PendingPreservationAsync(int limit, CancellationToken ct = default)
    {
        if (!SubmissionEnabled || !provider.PlatformChannel().IsPreservationConfigured || delegation is null)
            return [];

        var before = UtcNow.AddMinutes(-25);
        return await db.FiscalDocuments.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(d => d.Source == FiscalDocumentSource.CasaZen && d.Status == FiscalDocumentStatus.Issued
                && d.SdiStatus == FiscalDocumentSdiStatuses.Delivered && d.SdiTransmissionId != null && !d.SdiTransmissionId.StartsWith("openapi:")
                && d.SdiDelegationGrantedAt != null && d.SdiPreservationReceipt == null
                && (d.SdiPreservationAttemptedAt == null || d.SdiPreservationAttemptedAt < before))
            .OrderBy(d => d.SdiPreservationAttemptedAt ?? d.SdiStatusUpdatedAt)
            .ThenBy(d => d.Id)
            .Take(Math.Max(1, limit))
            .Select(d => new SdiSubmittedDocument(d.OrgId, d.Id, d.SdiTransmissionId!))
            .ToListAsync(ct);
    }

    public async Task<bool> PreserveAsync(Guid documentId, CancellationToken ct = default)
    {
        if (!SubmissionEnabled || !provider.PlatformChannel().IsPreservationConfigured || delegation is null)
            return false;

        var document = await db.FiscalDocuments.FirstOrDefaultAsync(d => d.Id == documentId, ct) ?? throw NotFound(documentId);
        if (document.Source != FiscalDocumentSource.CasaZen || document.Status != FiscalDocumentStatus.Issued
            || document.SdiStatus != FiscalDocumentSdiStatuses.Delivered || document.SdiTransmissionId is not { Length: > 0 } transmissionId
            || transmissionId.StartsWith("openapi:", StringComparison.Ordinal)
            || document.SdiPreservationReceipt is not null || document.SdiDelegationGrantedAt is null)
            return false;

        // Advance the queue even on a timeout or inactive grant. The gateway is idempotent on this document ID.
        document.SdiPreservationAttemptedAt = UtcNow;
        await db.SaveChangesAsync(ct);
        if (!await MandateValidAsync(document.OrgId, document.IssuerProfileId, document.SdiDelegationGrantedAt, ct, requireWorkspace: false)
            || !await UsesCasaZenChannelAsync(document.OrgId, ct))
            return false;

        var receipt = await provider.PlatformChannel().PreserveAsync(BuildSubmission(document), transmissionId, ct);
        if (!IsReceipt(receipt))
            return false;

        document.SdiPreservationReceipt = receipt;
        document.SdiPreservedAt = document.UpdatedAt = UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static bool IsReceipt(string? value) =>
        value is { Length: > 0 and <= 200 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    public async Task<SdiSubmittedDocument?> FindByTransmissionAsync(string transmissionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(transmissionId) || transmissionId.Length > FiscalDocument.SdiTransmissionIdMaxLength)
            return null;

        var id = transmissionId.Trim();
        // This lookup serves the legacy signed webhook. Openapi outcomes are linked through verified operations only.
        if (id.StartsWith("openapi:", StringComparison.Ordinal))
            return null;

        return await db.FiscalDocuments
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(d => d.Source == FiscalDocumentSource.CasaZen
                        && d.SdiTransmissionId == id
                        && d.SdiStatus != FiscalDocumentSdiStatuses.ManualDeclared)
            .Select(d => new SdiSubmittedDocument(d.OrgId, d.Id, d.SdiTransmissionId!))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<SdiIssuerRegistration>> IssuerRegistrationsAsync(HostScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        var organizationVat = await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.PartitaIvaNumber).FirstOrDefaultAsync(ct);
        var profiles = await db.OrgFiscalIssuerProfiles
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == orgId && p.CountryCode == OrgFiscalIssuerProfile.DefaultCountryCode)
            .Select(p => new { p.Id, p.PropertyOwnerId, p.IsAdditionalEntity, p.VatNumber })
            .ToListAsync(ct);

        // Only the issuers with a VAT number send electronic invoices to the SDI: the organization (its number is on its tax profile) and the owners that have one.
        var issuers = profiles
            .Where(p => !string.IsNullOrWhiteSpace(p.PropertyOwnerId is null && !p.IsAdditionalEntity ? organizationVat : p.VatNumber))
            .ToList();

        if (!scope.IsOrgWide && issuers.Count > 0)
        {
            var bookings = db.Bookings.IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter]).Where(b => b.OrgId == orgId).InScope(scope);
            var reachable = await db.FiscalDocuments
                .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .AsNoTracking()
                .Where(d => d.OrgId == orgId && d.IssuerProfileId != null && d.BookingId != null && bookings.Any(b => b.Id == d.BookingId))
                .Select(d => d.IssuerProfileId!.Value)
                .Distinct()
                .ToListAsync(ct);
            issuers = issuers.Where(p => reachable.Contains(p.Id)).ToList();
        }

        if (issuers.Count == 0)
            return [];

        // The last refusal of each issuer because its VAT number is not enabled (the document stays «to send»: its last change is the refusal) and the last submission the provider accepted.
        var documentsOfTheOrg = db.FiscalDocuments
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(d => d.OrgId == orgId && d.Source == FiscalDocumentSource.CasaZen && d.Status == FiscalDocumentStatus.Issued && d.IssuerProfileId != null);
        var refused = await documentsOfTheOrg
            .Where(d => d.SdiStatus == FiscalDocumentSdiStatuses.ToSend && d.SdiErrorCode == SdiSubmissionErrors.IssuerPending)
            .GroupBy(d => d.IssuerProfileId!.Value)
            .Select(g => new { Issuer = g.Key, Last = g.Max(d => d.UpdatedAt) })
            .ToDictionaryAsync(r => r.Issuer, r => r.Last, ct);
        var accepted = await documentsOfTheOrg
            .Where(d => d.SdiStatus == FiscalDocumentSdiStatuses.Submitted || d.SdiStatus == FiscalDocumentSdiStatuses.Delivered)
            .GroupBy(d => d.IssuerProfileId!.Value)
            .Select(g => new { Issuer = g.Key, Last = g.Max(d => d.SdiStatusUpdatedAt) })
            .ToDictionaryAsync(a => a.Issuer, a => a.Last, ct);

        return issuers
            .Select(p => new SdiIssuerRegistration(p.Id, p.PropertyOwnerId, RegistrationStateOf(p.Id, refused, accepted)))
            .ToList();
    }

    /// <summary>
    /// Where an issuer stands: <c>pending</c> when the provider refused a submission of it because its VAT number is not enabled and accepted none after that refusal; <c>registered</c> when it
    /// accepted one (a later acceptance clears an older refusal: the provider enabled the number since); <c>unknown</c> when nothing was submitted yet.
    /// </summary>
    private static string RegistrationStateOf(Guid issuer, IReadOnlyDictionary<Guid, DateTime> refused, IReadOnlyDictionary<Guid, DateTime?> accepted)
    {
        var hasAcceptance = accepted.TryGetValue(issuer, out var lastAccepted);
        if (refused.TryGetValue(issuer, out var lastRefused) && (!hasAcceptance || lastAccepted is null || lastAccepted < lastRefused))
            return SdiIssuerRegistrationStates.Pending;

        return hasAcceptance ? SdiIssuerRegistrationStates.Registered : SdiIssuerRegistrationStates.Unknown;
    }

    private SdiRecordResult Apply(FiscalDocument document, SdiOutcome outcome)
    {
        var current = document.SdiStatus;
        var now = UtcNow;
        switch (outcome.Kind)
        {
            case SdiOutcomeKind.Submitted:
                return SdiRecordResult.AlreadyRecorded;

            case SdiOutcomeKind.Delivered:
                if (current == FiscalDocumentSdiStatuses.Delivered)
                    return SdiRecordResult.AlreadyRecorded;
                if (current != FiscalDocumentSdiStatuses.Submitted)
                    return Ignored(document, outcome.Kind);

                document.SdiStatus = FiscalDocumentSdiStatuses.Delivered;
                document.SdiErrorCode = null;
                document.SdiErrorDetail = null;
                document.SdiStatusUpdatedAt = outcome.OccurredAt ?? now;
                document.UpdatedAt = now;
                Record(DomainEventType.FiscalDocumentSdiDelivered, document, null);
                logger.LogInformation("Fiscal document {DocumentId} of org {OrgId} delivered by the SDI", document.Id, document.OrgId);
                return SdiRecordResult.Recorded;

            case SdiOutcomeKind.Rejected:
                if (current == FiscalDocumentSdiStatuses.Rejected)
                    return SdiRecordResult.AlreadyRecorded;
                if (current == FiscalDocumentSdiStatuses.Delivered)
                    return Ignored(document, outcome.Kind);

                var code = SdiRejectionReasons.Normalize(outcome.ErrorCode);
                document.SdiStatus = FiscalDocumentSdiStatuses.Rejected;
                document.SdiErrorCode = code is null ? null : Truncate(code, FiscalDocument.SdiErrorCodeMaxLength);
                document.SdiErrorDetail = SdiRejectionReasons.Clean(outcome.ErrorDetail);
                document.SdiStatusUpdatedAt = outcome.OccurredAt ?? now;
                document.UpdatedAt = now;
                Record(DomainEventType.FiscalDocumentSdiRejected, document, document.SdiErrorCode);
                logger.LogInformation("Fiscal document {DocumentId} of org {OrgId} rejected by the SDI ({Code})", document.Id, document.OrgId, document.SdiErrorCode ?? "none");
                return SdiRecordResult.Recorded;

            default:
                throw new ArgumentOutOfRangeException(nameof(outcome), outcome.Kind, "Not an outcome of the SDI.");
        }
    }

    private SdiRecordResult Ignored(FiscalDocument document, SdiOutcomeKind kind)
    {
        logger.LogWarning(
            "Outcome {Outcome} of fiscal document {DocumentId} of org {OrgId} ignored: it contradicts the state {Status}",
            kind,
            document.Id,
            document.OrgId,
            document.SdiStatus);
        return SdiRecordResult.Ignored;
    }

    private void Record(DomainEventType type, FiscalDocument document, string? errorCode) =>
        events.Record(
            type,
            document.Id,
            new FiscalDocumentSdiPayload(document.Id, document.BookingId, document.SdiStatus, errorCode),
            dedupKey: $"{(type == DomainEventType.FiscalDocumentSdiRejected ? "fiscal-document-sdi-rejected" : "fiscal-document-sdi-delivered")}:{document.Id:N}",
            orgId: document.OrgId);

    public async Task<bool> ChannelIsOpenAsync(Guid orgId, CancellationToken ct = default) => await ChannelOfAsync(orgId, ct) == Channel.Open;

    private bool SubmissionEnabled => featureFlags is null || featureFlags.IsEnabled(FeatureFlags.SdiSubmission);

    private enum Channel
    {
        Closed,
        OrgOwn,
        Open,
    }

    // CasaZen pays the intermediary for every file it sends (a refused one too), so it sends only for the organizations that chose its channel (decision of 2026-12-04).
    private async Task<Channel> ChannelOfAsync(Guid orgId, CancellationToken ct)
    {
        if (!SubmissionEnabled || !await provider.WorkspaceReadyAsync(orgId, ct))
            return Channel.Closed;
        return await UsesCasaZenChannelAsync(orgId, ct) ? Channel.Open : Channel.OrgOwn;
    }

    private async Task<bool> UsesCasaZenChannelAsync(Guid orgId, CancellationToken ct)
    {
        if (featureFlags is null || !featureFlags.IsEnabled(FeatureFlags.SdiChannelChoice))
            return true;
        return await db.Orgs.AsNoTracking().AnyAsync(o => o.Id == orgId && o.SdiChannel == SdiChannel.CasaZen, ct);
    }

    private void CountAttempt(FiscalDocument document, DateTime at, string? errorCode) =>
        db.SdiSubmissionAttempts.Add(new SdiSubmissionAttempt
        {
            OrgId = document.OrgId,
            FiscalDocumentId = document.Id,
            AttemptedAt = at,
            Accepted = errorCode is null,
            ErrorCode = errorCode is null ? null : Truncate(errorCode, SdiSubmissionAttempt.ErrorCodeMaxLength),
            Provider = Truncate(string.IsNullOrWhiteSpace(provider.WorkspaceName()) ? "unknown" : provider.WorkspaceName(), SdiSubmissionAttempt.ProviderMaxLength),
        });

    /// <summary>Only an issued electronic invoice of CasaZen goes to the SDI: an imported document is read-only, a receipt, a Swiss document and a draft are no electronic invoice.</summary>
    private static void RequireElectronic(FiscalDocumentSource source, FiscalDocumentStatus status, string sdiStatus)
    {
        if (source != FiscalDocumentSource.CasaZen)
            throw new DomainRuleException(FiscalDocumentErrors.ReadOnly, "FiscalDocumentReadOnly");
        if (status != FiscalDocumentStatus.Issued || sdiStatus is FiscalDocumentSdiStatuses.NotApplicable or FiscalDocumentSdiStatuses.Unknown)
            throw new DomainRuleException(FiscalDocumentSdiErrors.NotElectronic, FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.NotElectronic));
    }

    private static void RequireNotWithTheProvider(FiscalDocument document)
    {
        if (document.SdiStatus == FiscalDocumentSdiStatuses.Submitted)
            throw new DomainConflictException(FiscalDocumentSdiErrors.NotToSend, FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.NotToSend));
        if (document.SdiStatus == FiscalDocumentSdiStatuses.Delivered)
            throw StateFinal();
    }

    private static DomainConflictException StateFinal() =>
        new(FiscalDocumentSdiErrors.StateFinal, FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.StateFinal));

    private static List<string> InvalidFieldsOf(SdiDeclaration declaration, FiscalDocument document, DateOnly today)
    {
        var invalid = new List<string>();
        if (declaration.Kind == SdiDeclarationKind.Sent)
        {
            if (declaration.Date is not { } day || day > today || (document.IssueDate is { } issued && day < issued))
                invalid.Add("date");
            if (string.IsNullOrWhiteSpace(declaration.Reference) || declaration.Reference.Trim().Length > FiscalDocument.SdiTransmissionIdMaxLength)
                invalid.Add("reference");
        }
        else if (declaration.Kind == SdiDeclarationKind.Rejected)
        {
            var code = SdiRejectionReasons.Normalize(declaration.ErrorCode);
            if (code is null || code.Length > FiscalDocument.SdiErrorCodeMaxLength)
                invalid.Add("errorCode");
        }
        else
        {
            invalid.Add("kind");
        }

        return invalid;
    }

    /// <summary>
    /// What the provider is given: the XML as it was issued, the issuer it is transmitted for (its VAT number, else its fiscal code, from the snapshot of the issue) and the name of the
    /// file the specifications of the SDI give (<see cref="SdiFileNames"/>), made of the transmitter the XML itself names.
    /// </summary>
    private static SdiDocumentSubmission BuildSubmission(FiscalDocument document)
    {
        var issuer = FiscalIssuerSnapshot.FromJson(document.IssuerSnapshot);
        var fiscalId = FiscalIdOf(issuer);
        if (issuer is null || fiscalId is null || document.IssuerProfileId is not { } profileId || string.IsNullOrWhiteSpace(document.FatturaPaXml))
            throw new DomainRuleException(FiscalDocumentSdiErrors.NotElectronic, FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.NotElectronic));

        var country = string.IsNullOrWhiteSpace(issuer.CountryCode) ? OrgFiscalIssuerProfile.DefaultCountryCode : issuer.CountryCode.Trim().ToUpperInvariant();
        var name = issuer.LegalName ?? issuer.OrgName ?? fiscalId;
        return new SdiDocumentSubmission(
            document.OrgId,
            document.Id,
            profileId,
            fiscalId,
            name,
            SdiFileNames.FromXml(document.FatturaPaXml, document.Id) ?? SdiFileNames.Of(country, fiscalId, document.Id),
            document.FatturaPaXml);
    }

    /// <summary>The fiscal id the file is transmitted for: the VAT number without its country prefix, else the fiscal code.</summary>
    private static string? FiscalIdOf(FiscalIssuerSnapshot? issuer)
    {
        if (issuer is null)
            return null;

        var vat = issuer.VatNumber?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(vat))
            return vat.StartsWith("IT", StringComparison.Ordinal) ? vat[2..] : vat;

        return string.IsNullOrWhiteSpace(issuer.FiscalCode) ? null : issuer.FiscalCode.Trim().ToUpperInvariant();
    }

    private async Task<FiscalDocumentSdiState> StateOfAsync(Guid documentId, StateSource d, CancellationToken ct)
    {
        var channelOpen = await ChannelIsOpenAsync(d.OrgId, ct);
        var electronic = d.Source == FiscalDocumentSource.CasaZen && d.Status == FiscalDocumentStatus.Issued
                         && d.SdiStatus is not (FiscalDocumentSdiStatuses.NotApplicable or FiscalDocumentSdiStatuses.Unknown);
        return new FiscalDocumentSdiState(
            documentId,
            d.SdiStatus,
            d.SdiErrorCode,
            d.SdiErrorDetail,
            d.SdiStatusUpdatedAt,
            channelOpen,
            CanSubmit: electronic && d.SdiStatus == FiscalDocumentSdiStatuses.ToSend,
            CanDeclare: electronic && d.SdiStatus is FiscalDocumentSdiStatuses.ToSend or FiscalDocumentSdiStatuses.ManualDeclared,
            CanCorrect: electronic && d.SdiStatus == FiscalDocumentSdiStatuses.Rejected && d.Purpose == FiscalDocumentPurpose.GuestStay && !d.Credited,
            Sandbox: workspaceSdi?.Sandbox == true);
    }

    private Task<bool> HasIssuedCreditNoteAsync(Guid documentId, CancellationToken ct) =>
        db.FiscalDocuments.AsNoTracking().AnyAsync(c => c.CreditedDocumentId == documentId && c.Status == FiscalDocumentStatus.Issued, ct);

    private sealed record StateSource(
        Guid OrgId,
        FiscalDocumentSource Source,
        FiscalDocumentStatus Status,
        FiscalDocumentPurpose Purpose,
        string SdiStatus,
        string? SdiErrorCode,
        string? SdiErrorDetail,
        DateTime? SdiStatusUpdatedAt,
        bool Credited);

    private static string CodeOfRefusal(SdiSubmissionResult answer) =>
        answer.Error is { } error && SdiSubmissionErrors.All.Contains(error, StringComparer.Ordinal)
            ? error
            : SdiSubmissionErrors.ProviderRefused;

    private static string LockKey(Guid documentId) => documentId.ToString("N");

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private static NotFoundException NotFound(Guid documentId) =>
        new($"Fiscal document {documentId} was not found") { Code = FiscalDocumentErrors.NotFound, MessageKey = "FiscalDocumentNotFound" };
}
