using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public sealed class SupplierFreeInvoiceTests
{
    private sealed class Fixture(ServiceRequestScenario s)
    {
        public Guid OrgId => s.SupplierOrgId;
        public FiscalDelegationState Grant = new(true, true, s.Clock.GetUtcNow().UtcDateTime.AddDays(-1), null);
        public bool Active = true;
        public bool Quota = true;
        public Mock<ISdiEInvoiceProvider> Provider { get; } = new(MockBehavior.Strict);
        public SupplierInvoiceDraft Draft { get; } = new(Guid.NewGuid(), s.Clock.TodayInRomeAsDateOnly(),
            new("Cliente Srl", "IT09876543217", "", "Via Test", "1", "00100", "Roma", "RM", "IT", "ABC1234", ""),
            [new("Servizio", 2, 25, 22, ""), new("Materiale", 1, 50, 10, "")], null);

        public async Task<SupplierFreeInvoiceService> CreateAsync(DocumentRegime regime = DocumentRegime.VatOrdinary)
        {
            var seller = await s.Db.Orgs.SingleAsync(o => o.Id == OrgId);
            seller.PartitaIvaNumber = "12345678903";
            seller.HasPartitaIva = true;
            var profile = new OrgFiscalIssuerProfile
            {
                OrgId = OrgId,
                LegalName = "Fornitore Srl",
                CountryCode = "IT",
                AddressStreet = "Via Roma",
                PostalCode = "00100",
                Province = "RM",
                City = "Roma",
                DocumentRegime = regime,
                VirtualStampConfirmed = regime == DocumentRegime.VatFlatRate,
            };
            s.Db.OrgFiscalIssuerProfiles.Add(profile);
            await s.Db.SaveChangesAsync();

            var delegation = new Mock<IFiscalDelegationService>();
            delegation.Setup(d => d.GetAsync(OrgId, default)).ReturnsAsync(() => Grant);
            var access = new Mock<IWorkspaceSdiAccess>();
            access.SetupGet(a => a.Sandbox).Returns(true);
            access.Setup(a => a.IsIssuerActiveAsync(OrgId, profile.Id, default)).ReturnsAsync(() => Active);
            access.Setup(a => a.HasQuotaAsync(OrgId, profile.Id, default)).ReturnsAsync(() => Quota);
            access.Setup(a => a.ThirdPartyAsync(default)).ReturnsAsync(new FatturaPaParty(new("IT", "01114601006"), null,
                "CasaZen", null, null, new("Via Milano", null, "20100", "Milano", "MI", "IT"), "RF01"));
            Provider.SetupGet(c => c.IsConfigured).Returns(true);
            return new(s.Db, delegation.Object, access.Object, TaxRuleCatalogs.Resolver(),
                new FatturaPaXmlBuilder(new(), NullLogger<FatturaPaXmlBuilder>.Instance),
                Provider.Object, new EphemeralDataProtectionProvider(), s.Clock);
        }
    }

    [Fact]
    public async Task Approval_requires_active_grant_quota_and_unchanged_preview_then_access_to_xml_survives_expiry()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var f = new Fixture(s);
        var service = await f.CreateAsync();
        var draft = f.Draft;
        Task<SupplierInvoicePreview> Preview() => service.PreviewAsync(f.OrgId, draft, default);

        f.Active = false;
        await Assert.ThrowsAsync<DomainForbiddenException>(Preview);
        f.Active = true;
        f.Quota = false;
        Assert.Equal("sdi_quota_exhausted", (await Assert.ThrowsAsync<DomainConflictException>(Preview)).Code);
        f.Quota = true;
        var preview = await Preview();
        Assert.Equal((100m, 16m, 116m), (preview.Net, preview.Vat, preview.Total));
        Assert.Contains("<SoggettoEmittente>TZ", preview.Xml);
        Assert.True(preview.Sandbox);
        Assert.Equal(preview, await Preview());
        var issue = new SupplierInvoiceIssue(draft, preview.PreviewHash, true);
        await Assert.ThrowsAsync<DomainRuleException>(() => service.IssueAsync(f.OrgId, issue with { Confirm = false }, "u", default));
        var changed = draft with { Recipient = draft.Recipient with { Name = "Cliente cambiato" } };
        await Assert.ThrowsAsync<DomainConflictException>(() => service.IssueAsync(f.OrgId, issue with { Draft = changed }, "u", default));
        Assert.False(await s.Db.SupplierFreeInvoices.AnyAsync());

        await service.IssueAsync(f.OrgId, issue, "u", default);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.IssueAsync(f.OrgId, issue, "u", default));
        var document = await s.Db.SupplierFreeInvoices.SingleAsync();
        Assert.Equal("CZL/2026/000001", document.Number);
        Assert.DoesNotContain("Cliente", document.ProtectedData);
        Assert.Null(await service.DownloadAsync(s.HostOrgId, draft.Id, default));
        f.Grant = f.Grant with { AddonActive = false };
        await service.ProcessAsync(f.OrgId, draft.Id, default);
        Assert.Equal("pending", document.Status);
        f.Provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), default), Times.Never);
        await Assert.ThrowsAsync<DomainForbiddenException>(() => service.DraftAsync(f.OrgId, draft.Id, default));
        var file = await service.DownloadAsync(f.OrgId, draft.Id, default);
        Assert.Contains(document.Number, file!.Xml);
        Assert.Equal("12345678903", file.IssuerFiscalId);
    }

    [Fact]
    public async Task Submission_keeps_one_attempt_until_definitive_rejection_and_limits_credits_to_original()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var f = new Fixture(s);
        var service = await f.CreateAsync();
        async Task Issue(SupplierInvoiceDraft draft)
        {
            var preview = await service.PreviewAsync(f.OrgId, draft, default);
            await service.IssueAsync(f.OrgId, new(draft, preview.PreviewHash, true), "supplier", default);
        }
        var files = new List<SdiDocumentSubmission>();
        f.Provider.Setup(c => c.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), default))
            .Callback<SdiDocumentSubmission, CancellationToken>((file, _) => files.Add(file))
            .ReturnsAsync(() => files.Count == 1 ? SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderError)
                : SdiSubmissionResult.Success(files.Count.ToString()));
        f.Provider.Setup(c => c.GetStatusAsync("2", default)).ReturnsAsync(new SdiStatusResult(SdiOutcomeKind.Rejected, "00311"));
        f.Provider.Setup(c => c.GetStatusAsync("3", default)).ReturnsAsync(new SdiStatusResult(SdiOutcomeKind.Delivered));
        var draft = f.Draft;
        async Task Tick()
        {
            s.Clock.Advance(TimeSpan.FromMinutes(10));
            await service.ProcessAsync(f.OrgId, draft.Id, default);
        }
        await Issue(draft);
        var row = await s.Db.SupplierFreeInvoices.SingleAsync();
        var number = row.Number;
        await Tick();
        Assert.Equal("pending", row.Status);
        await Assert.ThrowsAsync<DomainConflictException>(() => Issue(draft));
        await Tick();
        Assert.Equal(files[0], files[1]);
        await Tick();
        Assert.Equal("rejected", row.Status);
        await Assert.ThrowsAsync<DomainRuleException>(() => Issue(draft));
        var corrected = draft with { Recipient = draft.Recipient with { Code = "ABC9999" } };
        await Issue(corrected);
        Assert.Equal(number, row.Number);
        await Tick();
        Assert.NotEqual(files[1].DocumentId, files[2].DocumentId);
        f.Active = false;
        await Tick();
        Assert.Equal("delivered", row.Status);
        f.Active = true;
        var note = corrected with { Id = Guid.NewGuid(), CreditForId = row.Id };
        await Issue(note);
        var credit = await service.DownloadAsync(f.OrgId, note.Id, default);
        Assert.Contains("TD04", credit!.Xml);
        Assert.Contains(number, credit.Xml);
        await Assert.ThrowsAsync<DomainConflictException>(() => Issue(note with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public async Task Flat_rate_uses_N22_and_virtual_stamp_above_threshold_without_charging_the_recipient()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var f = new Fixture(s);
        var service = await f.CreateAsync(DocumentRegime.VatFlatRate);
        await Assert.ThrowsAsync<DomainRuleException>(() => service.PreviewAsync(f.OrgId, f.Draft, default));
        var draft = f.Draft with { Lines = [new("Prestazione", 1, 100, 0, "N2.2")] };
        var preview = await service.PreviewAsync(f.OrgId, draft, default);
        Assert.Equal((0m, 2m, 100m), (preview.Vat, preview.Stamp, preview.Total));
        Assert.Contains("<BolloVirtuale>SI", preview.Xml);
    }
}
