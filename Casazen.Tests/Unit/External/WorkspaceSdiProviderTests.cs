using System.Net;
using System.Text;
using System.Text.Json;
using System.Transactions;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.External;

public sealed class WorkspaceSdiProviderTests
{
    private const string Vat = "01234567897";
    private const string Xml = """
        <p:FatturaElettronica xmlns:p="http://ivaservizi.agenziaentrate.gov.it/docs/xsd/fatture/v1.2">
          <FatturaElettronicaHeader>
            <DatiTrasmissione>
              <IdTrasmittente><IdPaese>IT</IdPaese><IdCodice>00000000001</IdCodice></IdTrasmittente>
              <ProgressivoInvio>1</ProgressivoInvio>
              <CodiceDestinatario>AB12345</CodiceDestinatario>
            </DatiTrasmissione>
            <CedentePrestatore><DatiAnagrafici><IdFiscaleIVA><IdPaese>IT</IdPaese><IdCodice>01234567897</IdCodice></IdFiscaleIVA></DatiAnagrafici></CedentePrestatore>
          </FatturaElettronicaHeader>
          <FatturaElettronicaBody>
            <DatiGenerali><DatiGeneraliDocumento><TipoDocumento>TD01</TipoDocumento><Numero>CZ/1</Numero><Data>2026-03-05</Data><Divisa>EUR</Divisa></DatiGeneraliDocumento></DatiGenerali>
          </FatturaElettronicaBody>
        </p:FatturaElettronica>
        """;
    private const string Invoice = """
        {"id":"id-1","direction":"outgoing","state":"SENT","fiscal_id":"01234567897","document_number":"CZ/1",
         "issue_date":"2026-03-05","currency":"EUR","type":"TD01","details":{"sdi_status":"SENT"}}
        """;

    private readonly SdiDocumentSubmission submission = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Vat, "Esempio", "invoice.xml", Xml);
    private readonly Mock<ISdiEInvoiceProvider> legacy = new();
    private readonly Mock<IWorkspaceSdiAccess> access = new();
    private readonly WorkspaceSdiPermit permit = new("test-workspace", true);

    public WorkspaceSdiProviderTests()
    {
        legacy.SetupGet(x => x.IsConfigured).Returns(true);
        access.SetupGet(x => x.Sandbox).Returns(true);
        access.Setup(x => x.ReadyAsync(submission.OrgId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x => x.PermitAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>())).ReturnsAsync(permit);
        access.Setup(x => x.PollAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(permit);
        access.Setup(x => x.ReserveAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    [Fact]
    public async Task SubmitDocumentAsync_NoWorkspacePermission_NeverFallsBackToHistoricalAccount()
    {
        access.Setup(x => x.PermitAsync(submission, It.IsAny<CancellationToken>())).ReturnsAsync((WorkspaceSdiPermit?)null);
        var handler = new Handler();
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();

        Assert.True(await provider.WorkspaceReadyAsync(submission.OrgId, default));
        Assert.False(await provider.WorkspaceReadyAsync(Guid.NewGuid(), default));
        Assert.Equal("openapi", provider.WorkspaceName());
        var result = await provider.SubmitDocumentAsync(submission);
        Assert.Equal(SdiSubmissionErrors.IssuerPending, result.Error);
        Assert.Empty(handler.Calls);
        legacy.Verify(x => x.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SubmitDocumentAsync_QuotaExhausted_DoesNotContactProvider()
    {
        access.Setup(x => x.ReserveAsync(submission, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var handler = new Handler();
        await using var services = Services(handler);
        var result = await services.GetRequiredService<ISdiEInvoiceProvider>().SubmitDocumentAsync(submission);
        Assert.Equal("quota_exhausted", result.Detail);
        Assert.Empty(handler.Calls);
        await using var scope = services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceSdiOperations.ToListAsync());
    }

    [Fact]
    public async Task SubmitDocumentAsync_OuterRollbackAndReplay_UsesIndependentReservationAndSinglePaidPost()
    {
        var handler = new Handler(Valid, Sent);
        await using var services = Services(handler);
        SdiSubmissionResult result;
        using (var outer = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var first = services.CreateAsyncScope();
            result = await first.ServiceProvider.GetRequiredService<ISdiEInvoiceProvider>().SubmitDocumentAsync(submission);
        }
        Assert.True(result.Accepted);
        Assert.StartsWith("openapi:", result.TransmissionId);
        await using var next = services.CreateAsyncScope();
        var provider = next.ServiceProvider.GetRequiredService<ISdiEInvoiceProvider>();
        Assert.Equal(result, await provider.SubmitDocumentAsync(submission));
        Assert.Equal(new[] { "POST /IT-invoices_validate", "POST /IT-invoices" }, handler.Calls);
        var row = await next.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceSdiOperations.SingleAsync();
        Assert.Equal(("accepted", submission.OrgId, "id-1"), (row.Status, row.OrgId, row.ProviderId));
        Assert.DoesNotContain(Vat, row.VatHash);
        Assert.Equal(64, row.XmlHash.Length);
        access.Verify(x => x.ReserveAsync(submission, It.IsAny<CancellationToken>()), Times.Once);

        Assert.False((await provider.SubmitDocumentAsync(submission with { OrgId = Guid.NewGuid() })).Accepted);
        Assert.False((await provider.SubmitDocumentAsync(submission with { IssuerProfileId = Guid.NewGuid() })).Accepted);
        Assert.False((await provider.SubmitDocumentAsync(submission with { Xml = Xml.Replace("AB12345", "0000000") })).Accepted);
        access.SetupGet(x => x.Sandbox).Returns(false);
        Assert.False((await provider.SubmitDocumentAsync(submission)).Accepted);
        await Assert.ThrowsAsync<SdiProviderException>(() => provider.GetStatusAsync(result.TransmissionId!));
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task SubmitDocumentAsync_ProviderIdAlreadyAssignedToAnotherOperation_NeverLinksTwice()
    {
        var handler = new Handler(Valid, Sent, Valid, Sent);
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        Assert.True((await provider.SubmitDocumentAsync(submission)).Accepted);
        var other = submission with { DocumentId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var result = await provider.SubmitDocumentAsync(other);
        Assert.False(result.Accepted);
        Assert.Equal("openapi_uncertain", result.Detail);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.WorkspaceSdiOperations.CountAsync(x => x.ProviderId == "id-1"));
    }

    [Fact]
    public async Task SubmitDocumentAsync_SubmissionResponseForAnotherNumber_DoesNotLink()
    {
        var handler = new Handler(Valid, () => Json("{\"data\":" + Invoice.Replace("CZ/1", "CZ/2") + "}"));
        await using var services = Services(handler);
        var result = await services.GetRequiredService<ISdiEInvoiceProvider>().SubmitDocumentAsync(submission);
        Assert.False(result.Accepted);
        Assert.Equal("openapi_uncertain", result.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitDocumentAsync_LostReply_ReconcilesOnlyIdenticalInvoiceWithoutAnotherPost(bool same)
    {
        var original = Xml.Replace("00000000001", "00000000002").Replace("AB12345", same ? "AB12345" : "0000000");
        var handler = new Handler(Valid, Timeout, () => Json("{\"data\":[" + Invoice + "]}"), () => File(original));
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        var lost = await provider.SubmitDocumentAsync(submission);
        Assert.False(lost.Accepted);
        Assert.Equal("openapi_uncertain", lost.Detail);

        var retry = await provider.SubmitDocumentAsync(submission);
        Assert.Equal(same, retry.Accepted);
        Assert.Equal(new[] { "POST /IT-invoices_validate", "POST /IT-invoices", "GET /IT-invoices", "GET /IT-invoices/id-1" }, handler.Calls);
        access.Verify(x => x.ReserveAsync(submission, It.IsAny<CancellationToken>()), Times.Once);
        await using var scope = services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceSdiOperations.SingleAsync();
        Assert.Equal(same ? "accepted" : "uncertain", row.Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Invoice + "," + Invoice)]
    public async Task SubmitDocumentAsync_NoUniqueMatch_RefusesReplay(string candidates)
    {
        var handler = new Handler(Valid, Timeout, () => Json("{\"data\":[" + candidates + "]}"));
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        await provider.SubmitDocumentAsync(submission);
        var retry = await provider.SubmitDocumentAsync(submission);
        Assert.Equal("openapi_uncertain", retry.Detail);
        Assert.Equal(3, handler.Calls.Count);
        Assert.Equal("GET /IT-invoices", handler.Calls.Last());
    }

    [Fact]
    public async Task SubmitDocumentAsync_DefinitiveRefusal_AllowsNewAttemptAndReservesAgain()
    {
        var handler = new Handler(Valid, () => Json("{}", 422), Valid, Sent);
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        Assert.Equal(SdiSubmissionErrors.ProviderRefused, (await provider.SubmitDocumentAsync(submission)).Error);
        Assert.True((await provider.SubmitDocumentAsync(submission)).Accepted);
        access.Verify(x => x.ReserveAsync(submission, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("DONE", "DELIVERED", SdiOutcomeKind.Delivered)]
    [InlineData("DONE", "NOT_DELIVERED", SdiOutcomeKind.Delivered)]
    [InlineData("SENT", "DELIVERED", SdiOutcomeKind.Submitted)]
    [InlineData("ERROR", "ERROR", SdiOutcomeKind.Rejected)]
    [InlineData("ERROR", "REJECTED", SdiOutcomeKind.Rejected)]
    public async Task GetStatusAsync_WorkspaceId_VerifiesFinalXmlAndDoesNotInventPreservation(string state, string status, SdiOutcomeKind expected)
    {
        var handler = new Handler(Valid, Sent,
            () => Json(JsonSerializer.Serialize(new { data = new { id = "id-1", state, details = new { sdi_status = status, sdi_message = "Errore 00311: private" } } })),
            () => File(Xml));
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        var result = await provider.SubmitDocumentAsync(submission);
        access.Setup(x => x.PermitAsync(submission, It.IsAny<CancellationToken>())).ReturnsAsync((WorkspaceSdiPermit?)null);

        var outcome = await provider.GetStatusAsync(result.TransmissionId!);
        Assert.Equal(expected, outcome.Status);
        Assert.Equal(expected == SdiOutcomeKind.Rejected ? "00311" : null, outcome.ErrorCode);
        Assert.Null(outcome.PreservationReceipt);
        Assert.Null(await provider.PreserveAsync(submission, result.TransmissionId!));
        Assert.Equal(expected == SdiOutcomeKind.Submitted ? 3 : 4, handler.Calls.Count);
        legacy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetStatusAsync_ChangedXmlOrProviderId_NeverMarksDelivered()
    {
        var handler = new Handler(Valid, Sent, () => Json("""{"data":{"id":"id-1","state":"DONE","details":{"sdi_status":"DELIVERED"}}}"""),
            () => File(Xml.Replace("CZ/1", "CZ/2")));
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        var result = await provider.SubmitDocumentAsync(submission);
        await Assert.ThrowsAsync<SdiProviderException>(() => provider.GetStatusAsync(result.TransmissionId!.Replace("id-1", "id-2")));
        await Assert.ThrowsAsync<SdiProviderException>(() => provider.GetStatusAsync(result.TransmissionId!));
        Assert.Equal(4, handler.Calls.Count);
    }

    [Fact]
    public async Task GetStatusAsync_LegacyId_UsesOnlyHistoricalProvider()
    {
        legacy.Setup(x => x.GetStatusAsync("1234", It.IsAny<CancellationToken>())).ReturnsAsync(new SdiStatusResult(SdiOutcomeKind.Delivered));
        var handler = new Handler();
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        Assert.Same(legacy.Object, provider.PlatformChannel());
        Assert.Equal(SdiOutcomeKind.Delivered, (await provider.GetStatusAsync("1234")).Status);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task SubmitDocumentAsync_WrongXmlIssuerOrUnsafeDocument_DoesNotTransmit()
    {
        var handler = new Handler();
        await using var services = Services(handler);
        var provider = services.GetRequiredService<ISdiEInvoiceProvider>();
        Assert.False((await provider.SubmitDocumentAsync(submission with { IssuerFiscalId = "11111111111" })).Accepted);
        Assert.False((await provider.SubmitDocumentAsync(submission with { Xml = "<!DOCTYPE x><x/>" })).Accepted);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task SubmitDocumentAsync_SelfBilledInvoice_UsesItalianBuyer()
    {
        var selfBill = Xml.Replace("TD01", "TD17").Replace("CedentePrestatore", "CessionarioCommittente");
        var handler = new Handler(Valid, () => Json("{\"data\":" + Invoice.Replace("TD01", "TD17") + "}"));
        await using var services = Services(handler);
        Assert.True((await services.GetRequiredService<ISdiEInvoiceProvider>().SubmitDocumentAsync(submission with { Xml = selfBill })).Accepted);
    }

    private ServiceProvider Services(Handler handler)
    {
        var host = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Testing");
        var client = new OpenapiSdiClient(new HttpClient(handler), host, new ConfigurationManager(), NullLogger<OpenapiSdiClient>.Instance);
        var dbName = Guid.NewGuid().ToString();
        return new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddSingleton(Mock.Of<IBackgroundTenantScope>())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(access.Object)
            .AddSingleton(client)
            .AddScoped<ISdiEInvoiceProvider>(sp => new WorkspaceSdiProvider(sp.GetRequiredService<IServiceScopeFactory>(), legacy.Object))
            .BuildServiceProvider();
    }

    private static HttpResponseMessage Json(string body, int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Valid() => Json("""{"data":{"valid":true}}""");
    private static HttpResponseMessage Sent() => Json("{\"data\":" + Invoice + "}");
    private static HttpResponseMessage Timeout() => throw new TaskCanceledException();

    private static HttpResponseMessage File(string xml) =>
        new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    private sealed class Handler(params Func<HttpResponseMessage>[] replies) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Null(Transaction.Current);
            Assert.Equal("Bearer test-workspace", request.Headers.Authorization?.ToString());
            Assert.Equal("test.invoice.openapi.com", request.RequestUri!.Host);
            Calls.Add(request.Method.Method + " " + request.RequestUri.AbsolutePath);
            return Task.FromResult(replies[Calls.Count - 1]());
        }
    }
}
