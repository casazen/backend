using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// E17/F01/US02/T01 (NF-116, NF-86, ADR-019, ADR-022): the electronic invoices of CasaZen on their way to the SDI. With no provider nothing is ever «sent»; the provider's answer, the poll and a
/// declaration are the only ways a state changes; the outcomes are idempotent and a delivered invoice is never rejected afterwards (the rule the reuse of a number rests on).
/// </summary>
public class FiscalDocumentSdiTests
{
    private static readonly Guid OrgId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    private const string Xml =
        "<p:FatturaElettronica xmlns:p=\"http://ivaservizi.agenziaentrate.gov.it/docs/xsd/fatture/v1.2\" versione=\"FPR12\"><FatturaElettronicaHeader><DatiTrasmissione>"
        + "<IdTrasmittente><IdPaese>IT</IdPaese><IdCodice>09876543217</IdCodice></IdTrasmittente><ProgressivoInvio>ABCDE12345</ProgressivoInvio></DatiTrasmissione></FatturaElettronicaHeader></p:FatturaElettronica>";

    /// <summary>
    /// PROOF TEST: data and trust rule. With no provider configured (or a provider but the module off) no document ever reaches <c>submitted</c>, <c>delivered</c> or <c>manual_declared</c> by itself:
    /// the submission answers «not configured» and changes nothing, an outcome that is no answer of the provider (a «submitted», a delivery of a document never submitted) moves nothing, and the
    /// provider is never called. The manual declaration works all the same, and only with the day and the reference of a person.
    /// </summary>
    [Fact]
    public async Task Sdi_NoProvider_NeverMarksSent_Test()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db);
        var recorder = new DomainEventRecorder(db, new SdiTenant(), new FakeTimeProvider(Now));

        var service = Service(db, new UnconfiguredSdiEInvoiceProvider(), recorder: recorder);
        var answer = await service.SubmitAsync(document.Id);
        Assert.Equal((SdiSubmitOutcome.NotConfigured, FiscalDocumentSdiStatuses.ToSend), (answer.Outcome, answer.Status));

        var provider = Configured();
        var off = Service(db, provider.Object, new TestFeatureFlags(), recorder);
        Assert.Equal(SdiSubmitOutcome.NotConfigured, (await off.SubmitAsync(document.Id)).Outcome);
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);

        Assert.Equal(SdiRecordResult.AlreadyRecorded, await service.RecordOutcomeAsync(document.Id, new SdiOutcome(SdiOutcomeKind.Submitted)));
        Assert.Equal(SdiRecordResult.Ignored, await service.RecordOutcomeAsync(document.Id, new SdiOutcome(SdiOutcomeKind.Delivered)));
        var stored = await db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalDocumentSdiStatuses.ToSend, (string?)null, (DateTime?)null), (stored.SdiStatus, stored.SdiTransmissionId, stored.SdiStatusUpdatedAt));
        Assert.Empty(await db.OutboxEvents.ToListAsync());

        var invalid = await Assert.ThrowsAsync<DomainRuleException>(() => service.DeclareManuallyAsync(document.Id, new SdiDeclaration(SdiDeclarationKind.Sent)));
        Assert.Equal(FiscalDocumentSdiErrors.DeclarationInvalid, invalid.Code);
        Assert.Equal(["date", "reference"], Assert.IsAssignableFrom<List<string>>(invalid.Extensions["fields"]));
        Assert.Equal(FiscalDocumentSdiStatuses.ToSend, (await db.FiscalDocuments.AsNoTracking().SingleAsync()).SdiStatus);

        var declared = await service.DeclareManuallyAsync(document.Id, new SdiDeclaration(SdiDeclarationKind.Sent, new DateOnly(2026, 11, 19), "IT09876543217_AB123.xml"));
        Assert.Equal((FiscalDocumentSdiStatuses.ManualDeclared, true, false), (declared.Status, declared.CanDeclare, declared.CanSubmit));
        stored = await db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(("IT09876543217_AB123.xml", RomeCalendar.StartOfDayUtc(new DateOnly(2026, 11, 19))), (stored.SdiTransmissionId, stored.SdiStatusUpdatedAt));
    }

    [Fact]
    public async Task Submit_TheProviderAccepts_IsSubmittedOnce_WithTheIssuerAndTheFileOfTheStoredXml()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db);
        SdiDocumentSubmission? seen = null;
        var provider = Configured();
        provider.Setup(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()))
            .Callback<SdiDocumentSubmission, CancellationToken>((submission, _) => seen = submission)
            .ReturnsAsync(SdiSubmissionResult.Success("42"));
        var service = Service(db, provider.Object);

        var answer = await service.SubmitAsync(document.Id);

        Assert.Equal((SdiSubmitOutcome.Submitted, FiscalDocumentSdiStatuses.Submitted), (answer.Outcome, answer.Status));
        var stored = await db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalDocumentSdiStatuses.Submitted, "42", (string?)null), (stored.SdiStatus, stored.SdiTransmissionId, stored.SdiErrorCode));
        Assert.NotNull(seen);
        Assert.Equal((OrgId, document.Id, document.IssuerProfileId, "01234567897", "TEST Casa Vacanze Srl"), (seen.OrgId, seen.DocumentId, seen.IssuerProfileId, seen.IssuerFiscalId, seen.IssuerName));

        // The file is the one of the XML as it was issued, named as the specifications of the SDI say, after the transmitter the XML itself names.
        Assert.Equal(Xml, seen.Xml);
        Assert.True(SdiFileNames.IsValid(seen.FileName));
        Assert.StartsWith("IT09876543217_", seen.FileName, StringComparison.Ordinal);
        Assert.Equal(SdiFileNames.Of("IT", "09876543217", document.Id), seen.FileName);

        Assert.Equal(SdiSubmitOutcome.AlreadySubmitted, (await service.SubmitAsync(document.Id)).Outcome);
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(SdiSubmissionErrors.IssuerPending, SdiSubmissionErrors.IssuerPending)]
    [InlineData(SdiSubmissionErrors.ProviderError, SdiSubmissionErrors.ProviderError)]
    [InlineData("a_code_nobody_knows", SdiSubmissionErrors.ProviderRefused)]
    public async Task Submit_TheProviderRefuses_TheDocumentStaysToSend_WithTheCodeOfTheRefusalAndACleanedNote(string error, string stored)
    {
        await using var db = NewDb();
        var document = await SeedAsync(db);
        var provider = Configured();
        provider.Setup(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SdiSubmissionResult.Failure(error, "400 company_already_registered, write to someone@example.com"));
        var service = Service(db, provider.Object);

        var answer = await service.SubmitAsync(document.Id);

        Assert.Equal((SdiSubmitOutcome.Refused, FiscalDocumentSdiStatuses.ToSend, stored), (answer.Outcome, answer.Status, answer.ErrorCode));
        var row = await db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalDocumentSdiStatuses.ToSend, (string?)null, stored), (row.SdiStatus, row.SdiTransmissionId, row.SdiErrorCode));
        Assert.Equal("400 company_already_registered, write to ***", row.SdiErrorDetail);
    }

    [Fact]
    public async Task Submit_AnAcceptanceWithoutTheIdOfTheSubmission_IsNoAcceptance()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db);
        var provider = Configured();
        provider.Setup(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SdiSubmissionResult(true, " ", null));

        var answer = await Service(db, provider.Object).SubmitAsync(document.Id);

        Assert.Equal((SdiSubmitOutcome.Refused, FiscalDocumentSdiStatuses.ToSend), (answer.Outcome, answer.Status));
        Assert.Equal(FiscalDocumentSdiStatuses.ToSend, (await db.FiscalDocuments.AsNoTracking().SingleAsync()).SdiStatus);
    }

    [Fact]
    public async Task Submit_OnlyAnIssuedElectronicInvoiceOfCasazenGoesToTheSdi()
    {
        await using var db = NewDb();
        var provider = Configured();
        var service = Service(db, provider.Object);

        var missing = await Assert.ThrowsAsync<NotFoundException>(() => service.SubmitAsync(Guid.NewGuid()));
        Assert.Equal(FiscalDocumentErrors.NotFound, missing.Code);

        var imported = await SeedAsync(db, source: FiscalDocumentSource.Octorate);
        Assert.Equal(FiscalDocumentErrors.ReadOnly, (await Assert.ThrowsAsync<DomainRuleException>(() => service.SubmitAsync(imported.Id))).Code);

        var receipt = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.NotApplicable);
        var draft = await SeedAsync(db, status: FiscalDocumentStatus.Draft);
        Assert.Equal(FiscalDocumentSdiErrors.NotElectronic, (await Assert.ThrowsAsync<DomainRuleException>(() => service.SubmitAsync(receipt.Id))).Code);
        Assert.Equal(FiscalDocumentSdiErrors.NotElectronic, (await Assert.ThrowsAsync<DomainRuleException>(() => service.SubmitAsync(draft.Id))).Code);

        var delivered = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Delivered);
        Assert.Equal(FiscalDocumentSdiErrors.NotToSend, (await Assert.ThrowsAsync<DomainConflictException>(() => service.SubmitAsync(delivered.Id))).Code);
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task Preservation_RequiresAddonAndTheOriginalDelegation_AndRunsOnlyAfterDelivery(bool addon, bool sameGrant, bool allowed)
    {
        await using var db = NewDb();
        var provider = Configured();
        provider.SetupGet(p => p.IsPreservationConfigured).Returns(true);
        var document = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "42");
        document.SdiDelegationGrantedAt = Now.UtcDateTime;
        await db.SaveChangesAsync();
        var auth = new Mock<IFiscalDelegationService>();
        auth.Setup(d => d.GetIssuerAsync(OrgId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FiscalDelegationState(addon, true, sameGrant ? Now.UtcDateTime : Now.UtcDateTime.AddDays(1), null));
        provider.Setup(p => p.PreserveAsync(It.Is<SdiDocumentSubmission>(s => s.DocumentId == document.Id && s.Xml == Xml), "42", It.IsAny<CancellationToken>()))
            .ReturnsAsync("verified-receipt");
        var clock = new FakeTimeProvider(Now);
        var service = new FiscalDocumentSdiService(db, provider.Object, new DomainEventRecorder(db, new SdiTenant(), clock),
            clock, NullLogger<FiscalDocumentSdiService>.Instance, delegation: auth.Object);
        Assert.Empty(await service.PendingPreservationAsync(20));
        Assert.False(await service.PreserveAsync(document.Id));
        await service.RecordOutcomeAsync(document.Id, SdiOutcome.Of(new SdiStatusResult(SdiOutcomeKind.Delivered)));
        Assert.Null((await service.GetStateAsync(document.Id))!.PreservationReceipt);
        Assert.Equal(document.Id, Assert.Single(await service.PendingPreservationAsync(20)).DocumentId);
        Assert.Equal(allowed, await service.PreserveAsync(document.Id));
        Assert.Empty(await service.PendingPreservationAsync(20));
        var state = await service.GetStateAsync(document.Id);
        Assert.Equal(allowed ? "verified-receipt" : null, state!.PreservationReceipt);
        Assert.Equal(allowed ? Now.UtcDateTime : (DateTime?)null, state.PreservedAt);
        Assert.False(await service.PreserveAsync(document.Id));
        provider.Verify(p => p.PreserveAsync(It.IsAny<SdiDocumentSubmission>(), "42", It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task RecordOutcome_Delivered_IsRecordedOnce_AndALaterSubmittedNeverOverridesIt()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "42");
        var service = Service(db, Configured().Object);

        Assert.Equal(SdiRecordResult.Recorded, await service.RecordOutcomeAsync(document.Id, new SdiOutcome(SdiOutcomeKind.Delivered, OccurredAt: Now.UtcDateTime)));
        Assert.Equal(SdiRecordResult.AlreadyRecorded, await service.RecordOutcomeAsync(document.Id, new SdiOutcome(SdiOutcomeKind.Delivered)));
        Assert.Equal(SdiRecordResult.AlreadyRecorded, await service.RecordOutcomeAsync(document.Id, new SdiOutcome(SdiOutcomeKind.Submitted)));

        var stored = await db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalDocumentSdiStatuses.Delivered, Now.UtcDateTime), (stored.SdiStatus, stored.SdiStatusUpdatedAt));
        var recorded = Assert.Single(await db.OutboxEvents.AsNoTracking().ToListAsync());
        Assert.Equal((DomainEventType.FiscalDocumentSdiDelivered, document.Id, OrgId, $"fiscal-document-sdi-delivered:{document.Id:N}"), (recorded.EventType, recorded.EntityId, recorded.OrgId, recorded.DedupKey));
    }

    [Fact]
    public async Task RecordOutcome_Rejected_KeepsTheCodeAndACleanedReason_AndRecordsItsEventOnce()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "42");
        var service = Service(db, Configured().Object);

        var outcome = new SdiOutcome(SdiOutcomeKind.Rejected, "417", "Identificativo fiscale mancante, cliente mario.rossi@example.com RSSMRA80A01H501U 12345678901");
        Assert.Equal(SdiRecordResult.Recorded, await service.RecordOutcomeAsync(document.Id, outcome));
        Assert.Equal(SdiRecordResult.AlreadyRecorded, await service.RecordOutcomeAsync(document.Id, outcome with { ErrorCode = "00300" }));

        var stored = await db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalDocumentSdiStatuses.Rejected, "00417", "Identificativo fiscale mancante, cliente *** *** ***"), (stored.SdiStatus, stored.SdiErrorCode, stored.SdiErrorDetail));
        var recorded = Assert.Single(await db.OutboxEvents.AsNoTracking().ToListAsync());
        Assert.Equal((DomainEventType.FiscalDocumentSdiRejected, document.Id, $"fiscal-document-sdi-rejected:{document.Id:N}"), (recorded.EventType, recorded.EntityId, recorded.DedupKey));
        Assert.DoesNotContain("example.com", recorded.PayloadJson, StringComparison.Ordinal);

        Assert.Equal(SdiRecordResult.Ignored, await service.RecordOutcomeAsync(document.Id, new SdiOutcome(SdiOutcomeKind.Delivered)));
        Assert.Equal(FiscalDocumentSdiStatuses.Rejected, (await db.FiscalDocuments.AsNoTracking().SingleAsync()).SdiStatus);
    }

    [Fact]
    public async Task RecordOutcome_ADeliveredInvoice_IsNeverRejectedAfterwards()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Delivered, transmissionId: "42");
        var service = Service(db, Configured().Object);

        Assert.Equal(SdiRecordResult.Ignored, await service.RecordOutcomeAsync(document.Id, new SdiOutcome(SdiOutcomeKind.Rejected, "00417")));
        var declared = await Assert.ThrowsAsync<DomainConflictException>(() => service.DeclareManuallyAsync(document.Id, new SdiDeclaration(SdiDeclarationKind.Rejected, ErrorCode: "00417")));

        Assert.Equal(FiscalDocumentSdiErrors.StateFinal, declared.Code);
        Assert.Equal(FiscalDocumentSdiStatuses.Delivered, (await db.FiscalDocuments.AsNoTracking().SingleAsync()).SdiStatus);
        Assert.Empty(await db.OutboxEvents.ToListAsync());
    }

    [Fact]
    public async Task RecordOutcome_NeedsAnIssuedElectronicInvoiceOfCasazen()
    {
        await using var db = NewDb();
        var service = Service(db, Configured().Object);
        var imported = await SeedAsync(db, source: FiscalDocumentSource.Octorate, sdiStatus: FiscalDocumentSdiStatuses.Submitted);
        var receipt = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.NotApplicable);

        Assert.Equal(FiscalDocumentErrors.ReadOnly, (await Assert.ThrowsAsync<DomainRuleException>(() => service.RecordOutcomeAsync(imported.Id, new SdiOutcome(SdiOutcomeKind.Delivered)))).Code);
        Assert.Equal(FiscalDocumentSdiErrors.NotElectronic, (await Assert.ThrowsAsync<DomainRuleException>(() => service.RecordOutcomeAsync(receipt.Id, new SdiOutcome(SdiOutcomeKind.Delivered)))).Code);
        await Assert.ThrowsAsync<NotFoundException>(() => service.RecordOutcomeAsync(Guid.NewGuid(), new SdiOutcome(SdiOutcomeKind.Delivered)));
    }

    [Fact]
    public async Task Declare_TheDayAndTheReference_AreChecked_AndARejectionGoesThroughTheOneEntryOfTheOutcomes()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db);
        var service = Service(db, new UnconfiguredSdiEInvoiceProvider());

        foreach (var declaration in new[]
                 {
                     new SdiDeclaration(SdiDeclarationKind.Sent, new DateOnly(2026, 11, 21), "ref"),
                     new SdiDeclaration(SdiDeclarationKind.Sent, new DateOnly(2026, 11, 1), "ref"),
                     new SdiDeclaration(SdiDeclarationKind.Sent, new DateOnly(2026, 11, 19), "  "),
                 })
        {
            var invalid = await Assert.ThrowsAsync<DomainRuleException>(() => service.DeclareManuallyAsync(document.Id, declaration));
            Assert.Equal(FiscalDocumentSdiErrors.DeclarationInvalid, invalid.Code);
        }

        var noCode = await Assert.ThrowsAsync<DomainRuleException>(() => service.DeclareManuallyAsync(document.Id, new SdiDeclaration(SdiDeclarationKind.Rejected)));
        Assert.Equal(["errorCode"], Assert.IsAssignableFrom<List<string>>(noCode.Extensions["fields"]));

        var rejected = await service.DeclareManuallyAsync(document.Id, new SdiDeclaration(SdiDeclarationKind.Rejected, ErrorCode: "311", ErrorText: "Codice destinatario non valido"));
        Assert.Equal((FiscalDocumentSdiStatuses.Rejected, "00311", true), (rejected.Status, rejected.ErrorCode, rejected.CanCorrect));
        Assert.Single(await db.OutboxEvents.Where(e => e.EventType == DomainEventType.FiscalDocumentSdiRejected).ToListAsync());

        await service.DeclareManuallyAsync(document.Id, new SdiDeclaration(SdiDeclarationKind.Rejected, ErrorCode: "311"));
        Assert.Single(await db.OutboxEvents.ToListAsync());
        Assert.Equal(
            FiscalDocumentSdiErrors.StateFinal,
            (await Assert.ThrowsAsync<DomainConflictException>(() => service.DeclareManuallyAsync(document.Id, new SdiDeclaration(SdiDeclarationKind.Sent, new DateOnly(2026, 11, 19), "ref")))).Code);
    }

    [Fact]
    public async Task Declare_ADocumentTheProviderHas_IsDecidedByTheProvider()
    {
        await using var db = NewDb();
        var submitted = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "42");
        var service = Service(db, Configured().Object);

        var conflict = await Assert.ThrowsAsync<DomainConflictException>(
            () => service.DeclareManuallyAsync(submitted.Id, new SdiDeclaration(SdiDeclarationKind.Sent, new DateOnly(2026, 11, 19), "ref")));

        Assert.Equal(FiscalDocumentSdiErrors.NotToSend, conflict.Code);
        Assert.Equal(FiscalDocumentSdiStatuses.Submitted, (await db.FiscalDocuments.AsNoTracking().SingleAsync()).SdiStatus);
    }

    [Fact]
    public async Task Reads_OfTheJobAndTheWebhook_AreAcrossTheOrgs_AndNeverIncludeADocumentDeclaredByHand()
    {
        await using var db = NewDb();
        var other = Guid.NewGuid();
        var mine = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "42");
        var theirs = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "43", orgId: other);
        var declared = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.ManualDeclared, transmissionId: "IT09876543217_AB123.xml");
        await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Delivered, transmissionId: "44");
        var service = Service(db, Configured().Object);

        var submitted = await service.SubmittedDocumentsAsync(10);
        Assert.Equal(
            new[] { (OrgId, mine.Id, "42"), (other, theirs.Id, "43") }.OrderBy(t => t.Item2),
            submitted.Select(s => (s.OrgId, s.DocumentId, s.TransmissionId)).OrderBy(t => t.DocumentId));

        Assert.Equal(theirs.Id, (await service.FindByTransmissionAsync("43"))?.DocumentId);
        Assert.Null(await service.FindByTransmissionAsync("IT09876543217_AB123.xml"));
        Assert.Null(await service.FindByTransmissionAsync("unknown"));
        Assert.NotNull(declared);
    }

    [Fact]
    public async Task IssuerRegistrations_AreDerivedFromTheDocuments_AndAskTheProviderNothing()
    {
        await using var db = NewDb();
        var organization = await SeedAsync(db);
        var ownerWithVat = await SeedOwnerProfileAsync(db, "01111111113");
        await SeedOwnerProfileAsync(db, vatNumber: null);
        var provider = Configured();
        var service = Service(db, provider.Object);

        // Nothing was submitted for anyone: unknown (the VAT number is enabled at the first submission); an owner without a VAT number sends no electronic invoice.
        var unknown = await service.IssuerRegistrationsAsync(new HostScope(OrgId));
        Assert.Equal(
            new[] { (organization.IssuerProfileId!.Value, (Guid?)null, "unknown"), (ownerWithVat, (Guid?)OwnerOf(db, ownerWithVat), "unknown") }.OrderBy(t => t.Item1),
            unknown.Select(i => (i.IssuerProfileId, i.PropertyOwnerId, i.State)).OrderBy(t => t.IssuerProfileId));

        // The provider refuses the VAT number of the organization: pending, until a submission of it is accepted after the refusal.
        var refused = await SeedAsync(db, issuerProfileId: organization.IssuerProfileId, errorCode: SdiSubmissionErrors.IssuerPending);
        refused.UpdatedAt = new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();
        Assert.Equal("pending", (await service.IssuerRegistrationsAsync(new HostScope(OrgId))).Single(i => i.PropertyOwnerId is null).State);

        // A submission accepted before the refusal does not clear it; one accepted after it does, while the refused document is still «to send» (the provider enabled the number since).
        var before = await SeedAsync(db, issuerProfileId: organization.IssuerProfileId, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "41");
        before.SdiStatusUpdatedAt = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();
        Assert.Equal("pending", (await service.IssuerRegistrationsAsync(new HostScope(OrgId))).Single(i => i.PropertyOwnerId is null).State);
        var after = await SeedAsync(db, issuerProfileId: organization.IssuerProfileId, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "42");
        after.SdiStatusUpdatedAt = new DateTime(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();
        Assert.Equal("registered", (await service.IssuerRegistrationsAsync(new HostScope(OrgId))).Single(i => i.PropertyOwnerId is null).State);

        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        provider.Verify(p => p.GetStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task IssuerRegistrations_ACallerWithAPartialScope_SeesOnlyTheIssuersOfTheDocumentsOfHisProperties()
    {
        await using var db = NewDb();
        var organization = await SeedAsync(db);
        var ownerWithVat = await SeedOwnerProfileAsync(db, "01111111113");
        var ofHostA = await SeedAsync(db, issuerProfileId: organization.IssuerProfileId, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "1");
        await OnABookingOfAsync(db, ofHostA, "auth0|host-a");
        var ofHostB = await SeedAsync(db, issuerProfileId: ownerWithVat, sdiStatus: FiscalDocumentSdiStatuses.Submitted, transmissionId: "2");
        await OnABookingOfAsync(db, ofHostB, "auth0|host-b");
        var service = Service(db, Configured().Object);

        Assert.Equal(2, (await service.IssuerRegistrationsAsync(new HostScope(OrgId))).Count);
        Assert.Equal([organization.IssuerProfileId!.Value], (await service.IssuerRegistrationsAsync(new HostScope(OrgId, OwnerId: "auth0|host-a"))).Select(i => i.IssuerProfileId).ToArray());
        Assert.Equal([ownerWithVat], (await service.IssuerRegistrationsAsync(new HostScope(OrgId, OwnerId: "auth0|host-b"))).Select(i => i.IssuerProfileId).ToArray());
        Assert.Empty(await service.IssuerRegistrationsAsync(new HostScope(OrgId, OwnerId: "auth0|somebody-else")));
        Assert.Empty(await service.IssuerRegistrationsAsync(new HostScope(OrgId, GrantedToUserId: "auth0|collaborator-without-grants")));
    }

    [Fact]
    public async Task BillingSetup_TheIssuersWaitingForTheirVatNumber_AreCountedOnlyWhileTheChannelIsOpen()
    {
        await using var db = NewDb();
        var organization = await SeedAsync(db);
        await SeedAsync(db, issuerProfileId: organization.IssuerProfileId, errorCode: SdiSubmissionErrors.IssuerPending);
        var provider = Configured();
        var service = Service(db, provider.Object);
        var on = new TestFeatureFlags(FeatureFlags.FiscalDocumentIssuance, FeatureFlags.SdiSubmission);

        var contributor = new SdiIssuerRegistrationContributor(service, provider.Object, on);
        var items = await contributor.EvaluateAsync(OrgId, CancellationToken.None);

        Assert.True(await contributor.AppliesAsync(OrgId, CancellationToken.None));
        Assert.Equal(
            [("sdi_issuer_registration_pending", "italy", "pending", (int?)1)],
            items.Select(i => (i.Key, i.Section, i.Reason, i.Count)).ToList());

        // No channel, or the module off: nothing to look at, the section does not apply because of it.
        var closed = new SdiIssuerRegistrationContributor(Service(db, new UnconfiguredSdiEInvoiceProvider()), new UnconfiguredSdiEInvoiceProvider(), on);
        Assert.False(await closed.AppliesAsync(OrgId, CancellationToken.None));
        Assert.Empty(await closed.EvaluateAsync(OrgId, CancellationToken.None));
        var off = new SdiIssuerRegistrationContributor(service, provider.Object, new TestFeatureFlags());
        Assert.False(await off.AppliesAsync(OrgId, CancellationToken.None));
        Assert.Empty(await off.EvaluateAsync(OrgId, CancellationToken.None));
    }

    [Fact]
    public async Task Submit_WithTheChannelChoiceOn_SendsOnlyForAnOrgThatChoseCasazensChannel_AndCountsEveryFileSent()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db);
        var provider = Configured();
        provider.SetupSequence(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SdiSubmissionResult.Failure(SdiSubmissionErrors.IssuerPending, "not enabled yet"))
            .ReturnsAsync(SdiSubmissionResult.Success("42"));
        var choice = new TestFeatureFlags(FeatureFlags.FiscalDocumentIssuance, FeatureFlags.SdiSubmission, FeatureFlags.SdiChannelChoice);
        var service = Service(db, provider.Object, choice);

        // An org that has not chosen sends with its own service: nothing goes out, nothing is counted, and the state says there is no channel for it.
        var own = await service.SubmitAsync(document.Id);
        Assert.Equal((SdiSubmitOutcome.OwnChannel, FiscalDocumentSdiStatuses.ToSend), (own.Outcome, own.Status));
        Assert.False(await service.ChannelIsOpenAsync(OrgId));
        Assert.False((await service.GetStateAsync(document.Id))!.ProviderConfigured);
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(await db.SdiSubmissionAttempts.ToListAsync());

        // Without the choice every org is sent for, as before.
        Assert.True(await Service(db, provider.Object).ChannelIsOpenAsync(OrgId));

        (await db.Orgs.SingleAsync(o => o.Id == OrgId)).SdiChannel = SdiChannel.CasaZen;
        await db.SaveChangesAsync();

        Assert.True((await service.GetStateAsync(document.Id))!.ProviderConfigured);
        Assert.Equal(SdiSubmitOutcome.Refused, (await service.SubmitAsync(document.Id)).Outcome);
        Assert.Equal(SdiSubmitOutcome.Submitted, (await service.SubmitAsync(document.Id)).Outcome);

        // The intermediary bills every file, the refused one too.
        var attempts = await db.SdiSubmissionAttempts.AsNoTracking().OrderBy(a => a.ErrorCode == null).ToListAsync();
        Assert.Equal(
            [(OrgId, document.Id, false, (string?)SdiSubmissionErrors.IssuerPending, "test", Now.UtcDateTime), (OrgId, document.Id, true, null, "test", Now.UtcDateTime)],
            attempts.Select(a => (a.OrgId, a.FiscalDocumentId, a.Accepted, a.ErrorCode, a.Provider, a.AttemptedAt)).ToList());
    }

    [Fact]
    public async Task BillingSetup_AnOrgThatSendsWithItsOwnChannel_IsAskedNothingAboutTheRegistrations()
    {
        await using var db = NewDb();
        var organization = await SeedAsync(db);
        await SeedAsync(db, issuerProfileId: organization.IssuerProfileId, errorCode: SdiSubmissionErrors.IssuerPending);
        var provider = Configured();
        var choice = new TestFeatureFlags(FeatureFlags.FiscalDocumentIssuance, FeatureFlags.SdiSubmission, FeatureFlags.SdiChannelChoice);
        var contributor = new SdiIssuerRegistrationContributor(Service(db, provider.Object, choice), provider.Object, choice);

        Assert.False(await contributor.AppliesAsync(OrgId, CancellationToken.None));
        Assert.Empty(await contributor.EvaluateAsync(OrgId, CancellationToken.None));

        (await db.Orgs.SingleAsync(o => o.Id == OrgId)).SdiChannel = SdiChannel.CasaZen;
        await db.SaveChangesAsync();
        Assert.True(await contributor.AppliesAsync(OrgId, CancellationToken.None));
        Assert.Single(await contributor.EvaluateAsync(OrgId, CancellationToken.None));
    }

    [Fact]
    public async Task State_SaysWhatCanBeDone_AndWhyAnInvoiceIsStillToSend()
    {
        await using var db = NewDb();
        var toSend = await SeedAsync(db);
        var refused = await SeedAsync(db, errorCode: SdiSubmissionErrors.ProviderError);
        var rejected = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Rejected, errorCode: "00417");
        var receipt = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.NotApplicable);
        var service = Service(db, Configured().Object);

        Assert.Equal((true, true, false, true), Flags(await service.GetStateAsync(toSend.Id)));
        Assert.Equal(SdiSubmissionErrors.ProviderError, (await service.GetStateAsync(refused.Id))!.ErrorCode);
        Assert.Equal((false, false, true, true), Flags(await service.GetStateAsync(rejected.Id)));
        Assert.Equal((false, false, false, true), Flags(await service.GetStateAsync(receipt.Id)));
        Assert.Null(await service.GetStateAsync(Guid.NewGuid()));

        var noProvider = Service(db, new UnconfiguredSdiEInvoiceProvider());
        Assert.False((await noProvider.GetStateAsync(toSend.Id))!.ProviderConfigured);

        static (bool CanSubmit, bool CanDeclare, bool CanCorrect, bool Found) Flags(FiscalDocumentSdiState? state) =>
            (state?.CanSubmit ?? false, state?.CanDeclare ?? false, state?.CanCorrect ?? false, state is not null);
    }

    [Theory]
    [InlineData("sending", true)]
    [InlineData("uncertain", true)]
    [InlineData("accepted", true)]
    [InlineData("failed", false)]
    public async Task WorkspaceReservation_OnlyAnUnambiguousFailureAllowsManualFiling(string status, bool pending)
    {
        await using var db = NewDb();
        var doc = await SeedAsync(db);
        var issuerId = doc.IssuerProfileId!.Value;
        var access = new Mock<IWorkspaceSdiAccess>();
        access.Setup(x => x.IsIssuerActiveAsync(OrgId, issuerId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x => x.HasQuotaAsync(OrgId, issuerId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var clock = new FakeTimeProvider(Now);
        var service = new FiscalDocumentSdiService(db, Configured().Object, new DomainEventRecorder(db, new SdiTenant(), clock),
            clock, NullLogger<FiscalDocumentSdiService>.Instance, delegation: Delegation(db, true), workspaceSdi: access.Object);
        Assert.False((await service.GetStateAsync(doc.Id))!.CanSubmit);

        db.WorkspaceSdiOperations.Add(new WorkspaceSdiOperation
        {
            DocumentId = doc.Id,
            OrgId = OrgId,
            IssuerProfileId = issuerId,
            Status = status,
            VatHash = "vat",
            XmlHash = "xml",
            CreatedAt = Now.UtcDateTime,
            UpdatedAt = Now.UtcDateTime,
        });
        await db.SaveChangesAsync();
        var state = await service.GetStateAsync(doc.Id);
        Assert.Equal(pending, state!.CanSubmit);
        Assert.Equal(!pending, state.CanDeclare);
        var declaration = new SdiDeclaration(SdiDeclarationKind.Sent, new DateOnly(2026, 11, 19), "file.xml");
        if (pending)
        {
            var conflict = await Assert.ThrowsAsync<DomainConflictException>(() => service.DeclareManuallyAsync(doc.Id, declaration));
            Assert.Equal(FiscalDocumentSdiErrors.NotToSend, conflict.Code);
            await Assert.ThrowsAsync<DomainConflictException>(() => service.DeclareManuallyAsync(doc.Id,
                new SdiDeclaration(SdiDeclarationKind.Rejected, ErrorCode: "00417")));
        }
        else
        {
            Assert.Equal(FiscalDocumentSdiStatuses.ManualDeclared, (await service.DeclareManuallyAsync(doc.Id, declaration)).Status);
        }
    }

    [Fact]
    public async Task WorkspaceDocument_RequiresActivationOfTheExactIssuerEvenWithAvailableQuota()
    {
        await using var db = NewDb();
        var doc = await SeedAsync(db);
        var issuerId = doc.IssuerProfileId!.Value;
        var access = new Mock<IWorkspaceSdiAccess>();
        access.SetupGet(x => x.Sandbox).Returns(true);
        access.Setup(x => x.HasQuotaAsync(OrgId, issuerId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var provider = Configured();
        var clock = new FakeTimeProvider(Now);
        var service = new FiscalDocumentSdiService(db, provider.Object, new DomainEventRecorder(db, new SdiTenant(), clock),
            clock, NullLogger<FiscalDocumentSdiService>.Instance, delegation: Delegation(db, true), workspaceSdi: access.Object);

        var state = await service.GetStateAsync(doc.Id);
        Assert.True(state!.Sandbox);
        Assert.False(state.CanSubmit);
        await Assert.ThrowsAsync<DomainRuleException>(() => service.SubmitAsync(doc.Id));
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        access.Setup(x => x.IsIssuerActiveAsync(OrgId, issuerId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        Assert.True((await service.GetStateAsync(doc.Id))!.CanSubmit);
    }

    [Fact]
    public async Task WorkspaceDelegation_OwnerHasSeparateEntitlementMandateAndRevocation()
    {
        await using var db = NewDb();
        await SeedAsync(db);
        const string vat = "12345678903";
        var profileId = await SeedOwnerProfileAsync(db, vat);
        var owner = await db.OrgFiscalIssuerProfiles.SingleAsync(p => p.Id == profileId);
        owner.AddressStreet = "Via Roma";
        owner.PostalCode = "00100";
        owner.City = "Roma";
        owner.Province = "RM";
        var org = await db.Orgs.SingleAsync(o => o.Id == OrgId);
        org.CommercialPaymentConfirmed = true;
        org.SubscriptionStatus = SubscriptionStatus.Active;
        org.StripeCustomerId = "cus_test";
        await db.SaveChangesAsync();

        var legacy = Delegation(db, true);
        Assert.True((await legacy.GetAsync(OrgId)).CanSubmit);
        Assert.False((await legacy.GetIssuerAsync(OrgId, profileId)).CanSubmit);
        await Assert.ThrowsAsync<DomainRuleException>(() => legacy.SetIssuerAsync(OrgId, profileId, true, "actor"));

        var clock = new FakeTimeProvider(Now);
        var config = new ConfigurationBuilder().Build();
        var env = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Test");
        var flags = new TestFeatureFlags();
        using var http = new HttpClient();
        var client = new OpenapiSdiClient(http, env, config, NullLogger<OpenapiSdiClient>.Instance);
        var platform = new PlatformBillingSettingsService(db, env, config, clock, client, flags);
        var access = new WorkspaceSdiAccess(db, platform, client, env, config, clock, flags, Mock.Of<IServiceProvider>());
        var billing = new WorkspaceSdiBillingService(db, config, Mock.Of<IStripeBillingService>(), Mock.Of<IBillingEntryGate>(),
            new PublicSiteLinks(Options.Create(new PublicSiteOptions())), access, clock);
        var delegation = new FiscalDelegationService(db, Mock.Of<IFiscalAddonService>(), clock, billing);
        db.WorkspaceSdiPurchases.Add(new WorkspaceSdiPurchase
        {
            OrgId = OrgId,
            IssuerProfileId = profileId,
            Sandbox = true,
            VatHash = WorkspaceSdiAccess.VatHash(vat),
            Kind = "subscription",
            PriceId = "price_test",
            SessionId = "cs_test",
            Status = "active",
            CustomerId = "cus_test",
            SubscriptionId = "sub_test",
            PaidAt = Now.UtcDateTime,
            CurrentPeriodEnd = Now.AddDays(30).UtcDateTime,
        });
        await db.SaveChangesAsync();

        var initial = await delegation.GetIssuerAsync(OrgId, profileId);
        Assert.True(initial.AddonActive);
        Assert.False(initial.Delegated);
        var grant = await delegation.SetIssuerAsync(OrgId, profileId, true, "actor");
        Assert.True(grant.CanSubmit);
        Assert.Equal(vat, owner.SdiDelegationVatNumber);
        Assert.False((await delegation.GetIssuerAsync(Guid.NewGuid(), profileId)).CanSubmit);
        await Assert.ThrowsAsync<DomainRuleException>(() => delegation.SetIssuerAsync(Guid.NewGuid(), profileId, false, "actor"));
        Assert.True((await delegation.GetIssuerAsync(OrgId, profileId)).CanSubmit);

        Assert.False((await delegation.SetIssuerAsync(OrgId, profileId, false, "actor")).CanSubmit);
        Assert.True((await legacy.GetAsync(OrgId)).CanSubmit);
        var second = await delegation.SetIssuerAsync(OrgId, profileId, true, "actor");
        Assert.NotEqual(grant.GrantedAt, second.GrantedAt);
        var registration = new WorkspaceSdiIssuer
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            IssuerProfileId = profileId,
            VatHash = WorkspaceSdiAccess.VatHash(vat),
            GrantedAt = second.GrantedAt!.Value,
            ActivatedBy = "actor",
            ActivatedAt = Now.UtcDateTime,
        };
        db.WorkspaceSdiIssuers.Add(registration);
        await db.SaveChangesAsync();
        var profiles = new OwnerIssuerProfileService(db, new TestFeatureFlags(FeatureFlags.FiscalDocumentIssuance),
            TaxRuleCatalogs.Resolver(), clock, NullLogger<OwnerIssuerProfileService>.Instance);
        await profiles.SaveAsync(OrgId, owner.PropertyOwnerId!.Value, new SaveOwnerIssuerProfileCommand
        {
            Regime = DocumentRegime.VatOrdinary,
            VatNumber = "09876543217",
            CountryCode = "IT",
        }, "actor");
        Assert.NotNull(owner.SdiDelegationRevokedAt);
        Assert.NotNull(registration.RevokedAt);
        Assert.Equal("actor", registration.RevokedBy);
        Assert.False((await delegation.GetIssuerAsync(OrgId, profileId)).CanSubmit);
    }

    [Fact]
    public async Task WorkspaceOpenapiTransmission_NeverGoesToLegacyPreservation()
    {
        await using var db = NewDb();
        var provider = Configured();
        provider.SetupGet(p => p.IsPreservationConfigured).Returns(true);
        var doc = await SeedAsync(db, sdiStatus: FiscalDocumentSdiStatuses.Delivered, transmissionId: "openapi:accepted");
        var service = Service(db, provider.Object);
        Assert.Null(await service.FindByTransmissionAsync("openapi:accepted"));
        Assert.Empty(await service.PendingPreservationAsync(20));
        Assert.False(await service.PreserveAsync(doc.Id));
        provider.Verify(p => p.PreserveAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PaidAddonAndSameMandateAreRequired_ManualFilingStaysAvailable()
    {
        await using var db = NewDb();
        var document = await SeedAsync(db);
        var provider = Configured();
        var inactive = Service(db, provider.Object, active: false);
        var state = await inactive.GetStateAsync(document.Id);
        Assert.False(state!.CanSubmit);
        Assert.True(state.CanDeclare);
        Assert.Equal("fiscal_delegation_required", (await Assert.ThrowsAsync<DomainRuleException>(
            () => inactive.SubmitAsync(document.Id))).Code);

        var revoked = await Delegation(db, false).SetAsync(OrgId, false, "auth0|issuer");
        Assert.False(revoked.Delegated);
        Assert.NotNull(revoked.RevokedAt);
        await Delegation(db, false).SetAsync(OrgId, false, "auth0|issuer");
        var audit = Assert.Single(await db.RegulatoryDataAuditEntries.AsNoTracking().ToListAsync());
        Assert.Equal("sdi-submission-and-preservation/v1 revoked", audit.Changes);
        Assert.Equal(revoked.RevokedAt, audit.OccurredAt);
        Assert.Equal("fiscal_addon_required", (await Assert.ThrowsAsync<DomainRuleException>(
            () => Delegation(db, false).SetAsync(OrgId, true, "auth0|issuer"))).Code);

        var active = Service(db, provider.Object);
        Assert.False((await active.GetStateAsync(document.Id))!.CanSubmit);
        Assert.True((await Delegation(db, true).SetAsync(OrgId, true, "auth0|issuer")).CanSubmit);
        Assert.False((await active.GetStateAsync(document.Id))!.CanSubmit);
        await Assert.ThrowsAsync<DomainRuleException>(() => active.SubmitAsync(document.Id));
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task IssuanceOutbox_SendsOnce_NeverPicksUpAnEarlierManualDocument()
    {
        await using var db = NewDb();
        var manual = await SeedAsync(db);
        manual.SdiDelegationGrantedAt = null;
        await db.SaveChangesAsync();
        var document = await SeedAsync(db);
        var provider = Configured();
        provider.Setup(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SdiSubmissionResult.Success("1234"));
        var service = Service(db, provider.Object);
        var handler = new FiscalDocumentSubmissionHandler(db, service,
            new TestFeatureFlags(FeatureFlags.FiscalDocumentIssuance, FeatureFlags.SdiSubmission));
        var issued = new DomainEvent(Guid.NewGuid(), OrgId, DomainEventType.FiscalDocumentIssued, document.Id, Now.UtcDateTime, "{}");

        await handler.HandleAsync(issued with { EntityId = manual.Id }, CancellationToken.None);
        await handler.HandleAsync(issued with { OrgId = Guid.NewGuid() }, CancellationToken.None);
        await handler.HandleAsync(issued, CancellationToken.None);
        await handler.HandleAsync(issued, CancellationToken.None);

        Assert.Equal(FiscalDocumentSdiStatuses.ToSend, (await service.GetStateAsync(manual.Id))!.Status);
        Assert.Equal(FiscalDocumentSdiStatuses.Submitted, (await service.GetStateAsync(document.Id))!.Status);
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SupplierProfile_SavesWithoutAddon_ValidatesTaxIdentity_RequiresNewGrantOnVatChange()
    {
        await using var db = NewDb();
        db.Orgs.Add(new OrgEntity
        {
            Id = OrgId,
            OrgType = OrgType.Supplier,
            Name = "Tour",
            DisplayName = "Tour",
            Slug = "tour",
            ContactEmail = "tour@example.com",
        });
        await db.SaveChangesAsync();
        var input = new SupplierFiscalProfile("Tour", "IT01234567897", null, "Via Roma", "2", "00100",
            "Roma", "rm", "IT", "RF19", null, null, VirtualStampConfirmed: true);
        var unpaid = Delegation(db, false);
        await Assert.ThrowsAsync<DomainRuleException>(() => unpaid.SaveSupplierProfileAsync(
            OrgId, input with { VatNumber = "invalid" }, "auth0|supplier"));
        await Assert.ThrowsAsync<DomainRuleException>(() => unpaid.SaveSupplierProfileAsync(
            OrgId, input with { FatturaPaRegimeCode = "RF99" }, "auth0|supplier"));
        var saved = await unpaid.SaveSupplierProfileAsync(OrgId, input, "auth0|supplier");
        Assert.Equal("01234567897", saved.VatNumber);
        Assert.True(saved.VirtualStampConfirmed);
        Assert.Equal("RM", saved.Province);
        var ordinary = await unpaid.SaveSupplierProfileAsync(OrgId, input with { FatturaPaRegimeCode = "RF01" }, "auth0|supplier");
        Assert.True(ordinary.VirtualStampConfirmed);
        var active = Delegation(db, true);
        Assert.False((await active.GetAsync(OrgId)).CanSubmit);
        Assert.True((await active.SetAsync(OrgId, true, "auth0|supplier")).CanSubmit);
        await active.SaveSupplierProfileAsync(OrgId, input with { VatNumber = "09876543217" }, "auth0|supplier");
        Assert.False((await active.GetAsync(OrgId)).CanSubmit);
        var profile = await db.OrgFiscalIssuerProfiles.AsNoTracking().SingleAsync();
        Assert.Equal("auth0|supplier", profile.SdiDelegationRevokedBy);
        var audit = await db.RegulatoryDataAuditEntries.AsNoTracking().OrderBy(e => e.Changes).ToListAsync();
        Assert.Equal(new[] { "sdi-submission-and-preservation/v1 granted", "sdi-submission-and-preservation/v1 revoked-vat-change" },
            audit.Select(e => e.Changes));
        Assert.All(audit, e =>
        {
            Assert.Equal(profile.Id, e.EntityId);
            Assert.Equal(nameof(OrgFiscalIssuerProfile), e.EntityType);
            Assert.Equal("auth0|supplier", e.ChangedByUserId);
        });
    }

    // ---------------------------------------------------------------- helpers

    private static FiscalDelegationService Delegation(AppDbContext db, bool active)
    {
        var addon = new Mock<IFiscalAddonService>();
        addon.Setup(x => x.IsActiveAsync(OrgId, It.IsAny<CancellationToken>())).ReturnsAsync(active);
        return new FiscalDelegationService(db, addon.Object, new FakeTimeProvider(Now.AddDays(1)));
    }

    private static FiscalDocumentSdiService Service(AppDbContext db, ISdiEInvoiceProvider provider, IFeatureFlags? flags = null, IDomainEventRecorder? recorder = null,
        bool active = true) =>
        new(
            db,
            provider,
            recorder ?? new DomainEventRecorder(db, new SdiTenant(), new FakeTimeProvider(Now)),
            new FakeTimeProvider(Now),
            NullLogger<FiscalDocumentSdiService>.Instance,
            flags ?? new TestFeatureFlags(FeatureFlags.FiscalDocumentIssuance, FeatureFlags.SdiSubmission),
            delegation: Delegation(db, active));

    private static Mock<ISdiEInvoiceProvider> Configured()
    {
        var provider = new Mock<ISdiEInvoiceProvider>();
        provider.SetupGet(p => p.IsConfigured).Returns(true);
        provider.SetupGet(p => p.Name).Returns("test");
        return provider;
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"FiscalSdi_{Guid.NewGuid()}").Options, new SdiTenant(), TestDataProtection.Shared);

    private static async Task<FiscalDocument> SeedAsync(
        AppDbContext db,
        FiscalDocumentSource source = FiscalDocumentSource.CasaZen,
        FiscalDocumentStatus status = FiscalDocumentStatus.Issued,
        string sdiStatus = FiscalDocumentSdiStatuses.ToSend,
        string? transmissionId = null,
        string? errorCode = null,
        Guid? orgId = null,
        Guid? issuerProfileId = null)
    {
        var org = orgId ?? OrgId;
        if (!await db.OrgFiscalIssuerProfiles.AnyAsync(p => p.OrgId == org && p.PropertyOwnerId == null))
        {
            db.Orgs.Add(new OrgEntity
            {
                Id = org,
                Name = "TEST Casa Vacanze",
                Slug = $"test-{org:N}"[..20],
                DisplayName = "TEST Casa Vacanze",
                ContactEmail = "test@example.com",
                HasPartitaIva = true,
                PartitaIvaNumber = "01234567897",
                FiscalCode = "01234567897",
            });
            db.OrgFiscalIssuerProfiles.Add(new OrgFiscalIssuerProfile
            {
                OrgId = org,
                IssuerMode = DocumentIssuerMode.CasaZen,
                DocumentRegime = DocumentRegime.VatOrdinary,
                LegalName = "TEST Casa Vacanze Srl",
                AddressStreet = "Via Roma",
                PostalCode = "00100",
                City = "Roma",
                Province = "RM",
                SdiDelegationGrantedAt = Now.UtcDateTime,
                SdiDelegationGrantedBy = "auth0|issuer",
                SdiDelegationVatNumber = "01234567897",
                CountryCode = "IT",
            });
            await db.SaveChangesAsync();
        }

        var profile = issuerProfileId ?? (await db.OrgFiscalIssuerProfiles.AsNoTracking().FirstAsync(p => p.OrgId == org && p.PropertyOwnerId == null)).Id;
        var number = await db.FiscalDocuments.IgnoreQueryFilters().CountAsync(d => d.OrgId == org) + 1;
        var document = new FiscalDocument
        {
            OrgId = org,
            Source = source,
            Kind = FiscalDocumentKind.Invoice,
            Status = status,
            IssuerProfileId = profile,
            Series = "2026",
            SequenceNumber = status == FiscalDocumentStatus.Issued ? number : null,
            Number = status == FiscalDocumentStatus.Issued ? $"2026/{number}" : null,
            IssueDate = status == FiscalDocumentStatus.Issued ? new DateOnly(2026, 11, 10) : null,
            Currency = "EUR",
            Total = 110m,
            SdiStatus = sdiStatus,
            SdiDelegationGrantedAt = Now.UtcDateTime,
            SdiTransmissionId = transmissionId,
            SdiErrorCode = errorCode,
            FatturaPaXml = Xml,
            IssuerSnapshot = new FiscalIssuerSnapshot { LegalName = "TEST Casa Vacanze Srl", VatNumber = "01234567897", FiscalCode = "01234567897", CountryCode = "IT" }.ToJson(),
        };
        db.FiscalDocuments.Add(document);
        await db.SaveChangesAsync();
        return document;
    }

    /// <summary>The profile of an owner who issues, with its own VAT number (or none, a private person), in the org of the tests; its id.</summary>
    private static async Task<Guid> SeedOwnerProfileAsync(AppDbContext db, string? vatNumber)
    {
        var owner = new PropertyOwner { OrgId = OrgId, FirstName = "TEST", LastName = "Proprietario", Email = $"{Guid.NewGuid():N}@example.com" };
        db.PropertyOwners.Add(owner);
        var profile = new OrgFiscalIssuerProfile
        {
            OrgId = OrgId,
            PropertyOwnerId = owner.Id,
            IssuerMode = DocumentIssuerMode.CasaZen,
            LegalName = "TEST Proprietario",
            VatNumber = vatNumber,
            CountryCode = "IT",
        };
        db.OrgFiscalIssuerProfiles.Add(profile);
        await db.SaveChangesAsync();
        return profile.Id;
    }

    private static Guid OwnerOf(AppDbContext db, Guid profileId) => db.OrgFiscalIssuerProfiles.AsNoTracking().Single(p => p.Id == profileId).PropertyOwnerId!.Value;

    private static async Task OnABookingOfAsync(AppDbContext db, FiscalDocument document, string hostId)
    {
        var property = new Property { OrgId = OrgId, OwnerId = hostId, Name = "TEST Casa", Address = "Via 1", City = "Roma", Currency = "EUR" };
        var guest = new Guest { OrgId = OrgId, FirstName = "Test", LastName = "Guest", Email = $"{Guid.NewGuid():N}@example.com" };
        var booking = new Booking
        {
            OrgId = OrgId,
            PropertyId = property.Id,
            GuestId = guest.Id,
            CheckInDate = new DateTime(2026, 11, 1),
            CheckOutDate = new DateTime(2026, 11, 4),
            NumberOfGuests = 2,
            Status = BookingStatus.CheckedOut,
            Source = BookingSource.Direct,
            BasePrice = 100m,
            TotalPrice = 100m,
        };
        db.Properties.Add(property);
        db.Guests.Add(guest);
        db.Bookings.Add(booking);
        (await db.FiscalDocuments.SingleAsync(d => d.Id == document.Id)).BookingId = booking.Id;
        await db.SaveChangesAsync();
    }
}

internal sealed class SdiTenant : ITenantContext
{
    public Guid? OrgId => null;

    public bool FilterEnabled => false;
}
