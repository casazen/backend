using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class PlatformInvoiceDispatchTests
{
    private sealed class Channel : HttpMessageHandler
    {
        public bool LoseResponse { get; set; }
        public string? Document { get; private set; }
        public int Submissions { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("test.invoice.openapi.com", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            const string invoice = """{"id":"test-id","direction":"outgoing","fiscal_id":"01234567897","document_number":"CZ/2026/000001","issue_date":"2026-12-15","state":"DONE","details":{"sdi_status":"NOT_DELIVERED"}}""";
            if (path == "/IT-invoices_validate") return Response("""{"data":{"valid":true}}""");
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/IT-invoices", path);
                Document = await request.Content!.ReadAsStringAsync(ct);
                Submissions++;
                if (LoseResponse) throw new HttpRequestException();
                return Response("""{"data":{"id":"test-id","state":"NEW"}}""");
            }
            if (path == "/IT-invoices") return Response("{\"data\":[" + invoice + "]}");
            Assert.Equal("/IT-invoices/test-id", path);
            return request.Headers.Accept.Any(a => a.MediaType == "application/xml")
                ? Response(Document!, "application/xml")
                : Response("{\"data\":" + invoice + "}");
        }

        private static HttpResponseMessage Response(string text, string type = "application/json") =>
            new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, type) };
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 15, 11, 0, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendApprovedAsync_ResolvesLostResponsesWithoutDuplicates_AndSeparatesNonDelivery(bool loseResponse)
    {
        var clock = new Clock();
        var env = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Staging");
        var config = new ConfigurationBuilder().Build();
        using var handler = new Channel { LoseResponse = loseResponse };
        using var http = new HttpClient(handler);
        var client = new OpenapiSdiClient(http, env, config, NullLogger<OpenapiSdiClient>.Instance);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = new OrgEntity { Name = "TEST Buyer", DisplayName = "TEST Buyer", Slug = "test-destination", BillingCountry = "IT" };
        db.Orgs.Add(org);
        var issuer = new PlatformSettings(Guid.NewGuid(), "TEST CasaZen", "01234567897", "", "RF01",
            "Via Roma", "2", "00100", "Roma", "RM", "CZ", 0, 22, true, true, "external");
        db.PlatformBillingConfigurations.Add(new PlatformBillingConfiguration
        {
            Data = JsonSerializer.Serialize(issuer),
            Version = issuer.Version,
            Sandbox = true,
            UpdatedBy = "staff",
            LastCheck = "ok",
            OpenapiToken = "mock",
            UpdatedAt = DateTime.UtcNow,
            CheckedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var settings = new PlatformBillingSettingsService(db, env, config, clock, client,
            new TestFeatureFlags(FeatureFlags.StaffConsole, FeatureFlags.PlatformFiscalAutomation, FeatureFlags.SdiSubmission));
        var drafts = new PlatformInvoiceDraftService(db, settings,
            new FatturaPaXmlBuilder(new(), NullLogger<FatturaPaXmlBuilder>.Instance), clock);
        var dispatch = new PlatformInvoiceDispatch(db, settings, client, clock);
        var draft = new PlatformDraft(Guid.NewGuid(), Guid.Empty, org.Id, null, clock.TodayInRomeAsDateOnly(),
            new("TEST Buyer", "IT09876543217", "", "Via Test", "1", "00100", "Roma", "RM", "IT", "ABC1234", ""),
            [new("Servizio CasaZen", 1, 100, 22, "")], 0, "", false);
        var saved = await drafts.SaveAsync(draft, "staff", default);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.SendApprovedAsync(draft.Id, default));
        Assert.Equal(0, handler.Submissions);
        Assert.True(saved.CanIssue, string.Join(",", saved.Errors));
        await drafts.IssueAsync(new(draft.Id, saved.Draft.Version, saved.PreviewHash!, true), "staff", default);
        await dispatch.SendApprovedAsync(draft.Id, default);
        await dispatch.SendApprovedAsync(draft.Id, default);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.RetryAsync(draft.Id, "staff", default));
        await dispatch.RefreshAsync(draft.Id, default);
        Assert.Equal(1, handler.Submissions);
        var bill = await db.PlatformInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("non_delivery", bill.DispatchState);
        Assert.Equal("delivered", bill.SdiStatus);
        Assert.Equal("test-id", bill.SdiTransmissionId);
        Assert.NotEmpty(await dispatch.ReportAsync(bill.Id, default));
        var register = new PlatformFiscalRegister(db);
        Assert.Empty((await register.ListAsync(org.Id, null, null, 1, default)).Items);
        Assert.Equal(handler.Document, (await register.XmlAsync(bill.Id, null, null, default))!.Content);
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var archive = new SdiPreservationClient(http, Microsoft.Extensions.Options.Options.Create(new SdiPreservationOptions
        {
            Enabled = true,
            BaseUrl = "https://archive.invalid",
            ApiKey = "mock",
            ReceiptPublicKeyPem = key.ExportSubjectPublicKeyInfoPem()
        }));
        Assert.True(archive.IsConfigured);
        await dispatch.PreserveAsync(bill.Id, archive, default);
        Assert.Null((await db.PlatformInvoices.AsNoTracking().SingleAsync()).SdiPreservationAttemptedAt);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.RecordPreservationAsync(bill.Id, "proof", "staff", default));
    }
}
