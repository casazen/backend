using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Services;
using Casazen.Web.BackgroundJobs;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SellerElectronicInvoiceTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Seller_Xml_RequiresPaidDelegation_ThenTracksRejectionAndPreservation(bool paid, bool delegated)
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(ServiceRequestStatus.Completato);
        var now = s.Clock.GetUtcNow().UtcDateTime;
        var seller = await s.Db.Orgs.SingleAsync(o => o.Id == s.SupplierOrgId);
        var host = await s.Db.Orgs.SingleAsync(o => o.Id == s.HostOrgId);
        seller.PartitaIvaNumber = "12345678903";
        host.PartitaIvaNumber = "01234567897";
        foreach (var org in new[] { seller, host })
            s.Db.OrgFiscalIssuerProfiles.Add(new OrgFiscalIssuerProfile
            {
                OrgId = org.Id,
                LegalName = org.Name,
                CountryCode = "IT",
                AddressStreet = "Via Roma",
                PostalCode = "00100",
                Province = "RM",
                City = "Roma",
                DocumentRegime = DocumentRegime.VatOrdinary,
            });
        await s.Db.SaveChangesAsync();
        var p = new ServiceRequestPayment
        {
            ServiceRequest = request,
            ServiceRequestId = request.Id,
            SupplierOrg = seller,
            SupplierOrgId = seller.Id,
            PayerOrg = host,
            PayerOrgId = host.Id,
            AmountCents = 22000,
        };
        var access = new Mock<IWorkspaceSdiAccess>();
        access.Setup(a => a.IsIssuerActiveAsync(seller.Id, It.IsAny<Guid>(), default)).ReturnsAsync(true);
        access.Setup(a => a.ThirdPartyAsync(default)).ReturnsAsync(new FatturaPaParty(new("IT", "01114601006"), null,
            "CasaZen", null, null, new("Via Milano", null, "20100", "Milano", "MI", "IT"), "RF01"));
        var grant = new Mock<IFiscalDelegationService>();
        var auth = new FiscalDelegationState(paid, delegated, now.AddDays(-1), null);
        grant.Setup(g => g.GetAsync(seller.Id, default)).ReturnsAsync(() => auth);
        var channel = new Mock<ISdiEInvoiceProvider>(MockBehavior.Strict);
        var service = new SellerElectronicInvoices(s.Db, grant.Object, TaxRuleCatalogs.Resolver(),
            new FatturaPaXmlBuilder(new FatturaPaSchemaProvider(), NullLogger<FatturaPaXmlBuilder>.Instance),
            channel.Object, new EphemeralDataProtectionProvider(), access.Object, s.Clock);
        var state = new ServiceBilling();
        var d = new SellerDocument { Id = p.Id, Number = "CZ-001", IssuedAt = now, AmountCents = 22000, VatCents = 3967 };
        await service.EnqueueAsync(p, state, d, default);
        Task Tick() => service.AdvanceAsync(p, state, d, () => Task.CompletedTask, default);
        if (!paid || !delegated)
        {
            auth = new(true, true, now.AddDays(1), null);
            await Tick();
            Assert.Equal("manual", d.Status);
            Assert.Null(d.ProtectedSubmission);
            Assert.DoesNotContain("SoggettoEmittente", (await service.BuildAsync(p, state, d, default)).Xml);
            p.BillingJson = JsonSerializer.Serialize(state);
            s.Db.Attach(request);
            s.Db.ServiceRequestPayments.Add(p);
            await s.Db.SaveChangesAsync();
            s.Db.ChangeTracker.Clear();
            var linked = new Mock<ISupplierOrgContextResolver>();
            linked.Setup(x => x.GetLinkedSupplierOrgIdAsync(default)).ReturnsAsync(seller.Id);
            var archive = new SupplierFreeInvoiceService(s.Db, grant.Object, access.Object, TaxRuleCatalogs.Resolver(),
                Mock.Of<IFatturaPaXmlBuilder>(), channel.Object, new EphemeralDataProtectionProvider(), s.Clock);
            var controller = new SupplierInvoiceDocumentsController(s.Db, linked.Object, service, grant.Object, s.Clock, archive);
            auth = new(false, false, null, now);
            controller.ControllerContext.HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            async Task<JsonElement> ForRequest(Guid id)
            {
                var response = Assert.IsType<OkObjectResult>(await controller.List(default, requestId: id));
                return JsonSerializer.SerializeToElement(response.Value);
            }
            Assert.Equal(d.Id, (await ForRequest(request.Id))[0].GetProperty("Id").GetGuid());
            Assert.Equal(0, (await ForRequest(Guid.NewGuid())).GetArrayLength());
            var download = Assert.IsType<FileContentResult>(await controller.Download(d.Id, default));
            Assert.Contains("CZ-001", Encoding.UTF8.GetString(download.FileContents));
            Assert.IsType<ConflictResult>(await controller.Retry(d.Id, default));
            linked.Setup(x => x.GetLinkedSupplierOrgIdAsync(default)).ReturnsAsync(host.Id);
            Assert.Equal(0, (await ForRequest(request.Id)).GetArrayLength());
            Assert.IsType<NotFoundResult>(await controller.Download(d.Id, default));
            channel.VerifyNoOtherCalls();
            return;
        }

        channel.SetupGet(c => c.IsConfigured).Returns(true);
        var files = new List<SdiDocumentSubmission>();
        channel.Setup(c => c.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), default))
            .Callback<SdiDocumentSubmission, CancellationToken>((file, _) => files.Add(file))
            .ReturnsAsync(() => SdiSubmissionResult.Success(files.Count.ToString()));
        channel.Setup(c => c.GetStatusAsync("1", default)).ReturnsAsync(new SdiStatusResult(SdiOutcomeKind.Rejected, "00404"));
        channel.Setup(c => c.GetStatusAsync("2", default)).ReturnsAsync(new SdiStatusResult(SdiOutcomeKind.Delivered));
        channel.SetupSequence(c => c.PreserveAsync(It.IsAny<SdiDocumentSubmission>(), "2", default))
            .ReturnsAsync((string?)null).ReturnsAsync("receipt");
        await Tick();
        Assert.Equal("submitted", d.Status);
        Assert.Contains("<SoggettoEmittente>TZ", files.Single().Xml);
        Assert.DoesNotContain("Via Roma", d.ProtectedSubmission!);
        await Tick();
        Assert.Equal("00404", Assert.Single(d.Rejections).Code);
        await Tick();
        Assert.Single(files);
        d.Retry();
        await Tick();
        Assert.NotEqual(files[0].DocumentId, files[1].DocumentId);
        auth = auth with { AddonActive = false };
        await Tick();
        Assert.Equal("delivered", d.Status);
        Assert.Null(d.PreservationReceipt);
        await Tick();
        Assert.Equal("preserved", d.Status);
        Assert.Equal("receipt", d.PreservationReceipt);
        Assert.Equal(files[1], service.Stored(p, d));
        var afterDowngrade = new SellerDocument { Id = Guid.NewGuid(), IssuedAt = now };
        await service.EnqueueAsync(p, new ServiceBilling(), afterDowngrade, default);
        Assert.Equal("manual", afterDowngrade.Status);
        auth = auth with { AddonActive = true };
        var credit = new SellerDocument
        {
            Id = Guid.NewGuid(),
            Kind = "credit",
            Number = "NC-01",
            IssuedAt = now,
            AmountCents = 11000,
            VatCents = 1984
        };
        await service.EnqueueAsync(p, state, credit, default);
        var note = (await service.BuildAsync(p, state, credit, default)).Xml;
        Assert.Contains("TD04", note);
        Assert.Contains("CZ-001", note);
        auth = auth with { Delegated = false };
        await service.AdvanceAsync(p, state, credit, () => Task.CompletedTask, default);
        Assert.Equal("manual", credit.Status);
        Assert.Equal(2, files.Count);
    }
}
