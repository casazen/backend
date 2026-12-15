using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Infrastructure.External.Sdi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.External;

public sealed class OpenapiSdiClientTests
{
    private const string Token = "sandbox-test.token";
    private const string Vat = "01234567897";
    private const string Company = """{"data":{"fiscal_id":"01234567897","active":true,"customer_invoice":true}}""";
    private const string Item = """
        {"id":"id-1","direction":"outgoing","state":"SENT","fiscal_id":"01234567897","document_number":"CZ/1",
         "issue_date":"2026-03-05","total_amount_including_tax":122.00,"currency":"EUR","type":"TD01","details":{"sdi_status":"SENT"}}
        """;
    private const string Xml = """
        <p:FatturaElettronica xmlns:p="http://ivaservizi.agenziaentrate.gov.it/docs/xsd/fatture/v1.2">
          <FatturaElettronicaHeader>
            <CedentePrestatore><DatiAnagrafici><IdFiscaleIVA><IdPaese>IT</IdPaese><IdCodice>01234567897</IdCodice></IdFiscaleIVA></DatiAnagrafici></CedentePrestatore>
          </FatturaElettronicaHeader>
          <FatturaElettronicaBody>
            <DatiGenerali><DatiGeneraliDocumento><TipoDocumento>TD01</TipoDocumento><Numero>CZ/1</Numero><Data>2026-03-05</Data><Divisa>EUR</Divisa></DatiGeneraliDocumento></DatiGenerali>
          </FatturaElettronicaBody>
        </p:FatturaElettronica>
        """;

    [Theory]
    [InlineData("Development", "production")]
    [InlineData("Testing", null)]
    [InlineData("Staging", null)]
    [InlineData("Production", "test")]
    public async Task SubmitAsync_OutsideProduction_RefusesLiveEndpoint(string env, string? railway)
    {
        var handler = new Handler();
        var result = await Client(handler, env, railway).SubmitAsync(Token, false, Xml, default);

        Assert.Equal("openapi_live_forbidden", result.Error);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("""{"data":[]}""", true)]
    [InlineData("""{"success":true,"data":[{"fiscal_id":"01234567897","name":"private"}]}""", true)]
    [InlineData("""{"success":false,"data":[]}""", false)]
    [InlineData("""{"data":{}}""", false)]
    public async Task CheckAccountAsync_ProbesReadOnlyAndNeverReturnsCompanyData(string json, bool valid)
    {
        var handler = new Handler(() => Json(json));
        var result = await Client(handler).CheckAccountAsync(Token, true, default);
        Assert.Equal(valid, result.Success);
        var call = Assert.Single(handler.Calls);
        Assert.Equal(("GET", "https://test.invoice.openapi.com/IT-configurations"), (call.Method, call.Url));
        Assert.DoesNotContain("private", result.ToString());
        Assert.DoesNotContain(Vat, result.ToString());
    }

    [Fact]
    public async Task CheckAsync_Production_UsesDedicatedAccountAndPinnedHost()
    {
        var handler = new Handler(() => Json(Company));
        var result = await Client(handler, "Production", "production").CheckAsync(Token, false, $"IT{Vat}", default);

        Assert.True(result.Success);
        var call = Assert.Single(handler.Calls);
        Assert.Equal("https://invoice.openapi.com/IT-configurations/" + Vat, call.Url);
        Assert.Equal($"Bearer {Token}", call.Auth);
    }

    [Fact]
    public async Task CheckAsync_InvalidCredentialOrIssuer_NoRequests()
    {
        var handler = new Handler();
        var client = Client(handler);
        Assert.Equal("openapi_unconfigured", (await client.CheckAsync("bad\nheader", true, Vat, default)).Error);
        Assert.Equal("openapi_invalid_issuer", (await client.CheckAsync(Token, true, "../foo", default)).Error);
        Assert.Equal("openapi_invalid_id", (await client.StatusAsync(Token, true, "../foo", default)).Error);
        Assert.Equal("openapi_invalid_id", (await client.DownloadAsync(Token, true, "foo?x=1", default)).Error);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData(404, "{}", "POST")]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":true,"customer_invoice":false}}""", "PATCH")]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":true}}""", "PATCH")]
    public async Task ActivateAsync_MissingOrDisabled_EnablesOnlySalesAndVerifies(int status, string initial, string method)
    {
        var handler = new Handler(() => Json(initial, status), () => Json("""{"success":true}"""), () => Json(Company));
        var result = await Client(handler).ActivateAsync(Token, true, Vat, "Esempio", "staff@example.test", default);

        Assert.True(result.Success);
        Assert.Equal(new[] { "GET", method, "GET" }, handler.Calls.Select(c => c.Method));
        var activation = handler.Calls[1];
        Assert.Equal("https://test.invoice.openapi.com/IT-configurations" + (method == "PATCH" ? "/" + Vat : ""), activation.Url);
        using var json = JsonDocument.Parse(activation.Payload);
        Assert.True(json.RootElement.GetProperty("customer_invoice").GetBoolean());
        if (method == "POST")
        {
            Assert.Equal(Vat, json.RootElement.GetProperty("fiscal_id").GetString());
            Assert.Equal("staff@example.test", json.RootElement.GetProperty("email").GetString());
            Assert.Equal("Esempio", json.RootElement.GetProperty("name").GetString());
        }
        Assert.Equal(method == "PATCH" ? 1 : 4, json.RootElement.EnumerateObject().Count());
    }

    [Theory]
    [InlineData(200, Company, null)]
    [InlineData(200, """{"data":{"fiscal_id":"11111111111","active":true,"customer_invoice":true}}""", "openapi_invalid_response")]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":false,"customer_invoice":true}}""", "openapi_issuer_inactive")]
    [InlineData(200, """{"success":false}""", "openapi_invalid_response")]
    [InlineData(401, "{}", "openapi_unauthorized")]
    [InlineData(403, "{}", "openapi_forbidden")]
    [InlineData(500, "{}", "openapi_unavailable")]
    public async Task ActivateAsync_AlreadyActiveOrCheckFailed_DoesNotMutate(int status, string initial, string? expected)
    {
        var handler = new Handler(() => Json(initial, status));
        var result = await Client(handler).ActivateAsync(Token, true, Vat, "Esempio", "staff@example.test", default);

        Assert.Equal(expected, result.Error);
        Assert.Equal("GET", Assert.Single(handler.Calls).Method);
    }

    [Fact]
    public async Task ValidateAndSubmitAsync_ValidXml_OnlyOneRealSubmission()
    {
        var handler = new Handler(() => Json("""{"data":{"valid":true}}"""), () => Json("{\"data\":" + Item + "}"));
        var client = Client(handler);
        Assert.True((await client.ValidateAsync(Token, true, Xml, default)).Success);
        var result = await client.SubmitAsync(Token, true, Xml, default);

        Assert.True(result.Success);
        Assert.Equal(("id-1", "SENT", "SENT"), (result.Id, result.State, result.SdiStatus));
        Assert.Equal("https://test.invoice.openapi.com/IT-invoices_validate", handler.Calls[0].Url);
        Assert.Equal("https://test.invoice.openapi.com/IT-invoices", handler.Calls[1].Url);
        Assert.All(handler.Calls, call =>
        {
            Assert.Equal($"Bearer {Token}", call.Auth);
            Assert.Equal("application/xml", call.ContentType);
            Assert.Equal("POST", call.Method);
            Assert.Equal(Xml, call.Payload);
        });
    }

    [Fact]
    public async Task ValidateAsync_InvalidXml_DoesNotSubmit()
    {
        var handler = new Handler(() => Json("""{"data":{"valid":false,"message":"private"}}"""));
        Assert.Equal("openapi_invalid_xml", (await Client(handler).ValidateAsync(Token, true, Xml, default)).Error);
        Assert.EndsWith("/IT-invoices_validate", Assert.Single(handler.Calls).Url);
    }

    [Theory]
    [InlineData(200, "not json", true)]
    [InlineData(200, """{"data":{"state":"NEW"}}""", true)]
    [InlineData(200, """{"data":{"id":"a","direction":"incoming"}}""", true)]
    [InlineData(400, "{}", false)]
    [InlineData(402, "{}", false)]
    [InlineData(403, "{}", false)]
    [InlineData(408, "{}", true)]
    [InlineData(422, "{}", false)]
    [InlineData(503, "{}", true)]
    public async Task SubmitAsync_Failure_DistinguishesUncertainOutcomeWithoutRetries(int status, string body, bool uncertain)
    {
        var handler = new Handler(() => Json(body, status));
        var result = await Client(handler).SubmitAsync(Token, true, Xml, default);

        Assert.False(result.Success);
        Assert.Equal(uncertain, result.Uncertain);
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitAsync_LostReply_DoesNotRetryOrReturnSensitiveInformation(bool timeout)
    {
        var handler = new Handler(() => throw (timeout ? new TaskCanceledException(Token) : new HttpRequestException(Token)));
        var result = await Client(handler).SubmitAsync(Token, true, Xml, default);

        Assert.True(result.Uncertain);
        Assert.Equal(timeout ? "openapi_timeout" : "openapi_unavailable", result.Error);
        Assert.DoesNotContain(Token, result.ToString());
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData("DONE", "DELIVERED", null)]
    [InlineData("DONE", "NOT_DELIVERED", null)]
    [InlineData("SENT", "DELIVERED", null)]
    [InlineData("NEW", "BOOKED", null)]
    [InlineData("ERROR", "ERROR", "00311")]
    [InlineData("ERROR", "REJECTED", "00311")]
    public async Task StatusAsync_IdentifiedInvoice_SeparatesStateAndSdiOutcome(string state, string status, string? expectedCode)
    {
        var handler = new Handler(() => Json(JsonSerializer.Serialize(new
        {
            data = new
            {
                id = "id-1",
                state,
                details = new { sdi_status = status, sdi_id = "123456", sdi_filename = "IT01234567897_aB01Z.xml.p7m", sdi_message = "Errore 00311: private" },
            },
        })));
        var result = await Client(handler).StatusAsync(Token, true, "id-1", default);

        Assert.True(result.Success);
        Assert.Equal((state, status, expectedCode, "123456"), (result.State, result.SdiStatus, result.RejectCode, result.SdiId));
        Assert.Equal("IT01234567897_aB01Z.xml.p7m", result.SdiFileName);
        Assert.DoesNotContain("private", result.ToString());
        Assert.Equal("https://test.invoice.openapi.com/IT-invoices/id-1", Assert.Single(handler.Calls).Url);
    }

    [Theory]
    [InlineData("../IT01234567897_00001.xml")]
    [InlineData("IT01234567897_00001.xml.exe")]
    [InlineData("IT01234567897_00001.xml\n")]
    public async Task StatusAsync_UnsafeStorageIdentifiersAreNotPersisted(string filename)
    {
        var handler = new Handler(() => Json(JsonSerializer.Serialize(new
        {
            data = new { id = "id-1", state = "DONE", details = new { sdi_status = "DELIVERED", sdi_filename = filename, sdi_id = new string('1', 65) } },
        })));
        var result = await Client(handler).StatusAsync(Token, true, "id-1", default);
        Assert.True(result.Success);
        Assert.Null(result.SdiFileName);
        Assert.Null(result.SdiId);
        Assert.Equal("DELIVERED", result.SdiStatus);
    }

    [Fact]
    public async Task StatusAsync_WrongId_RefusesAnotherInvoice()
    {
        var handler = new Handler(() => Json("{\"data\":" + Item + "}"));
        Assert.False((await Client(handler).StatusAsync(Token, true, "id-2", default)).Success);
    }

    [Fact]
    public async Task FindAsync_OutboundUniqueMatch_CrossChecksResultsEvenWithServerFilters()
    {
        var handler = new Handler(() => Json("{\"data\":[" + Item + "]}"));
        var result = await Client(handler).FindAsync(Token, true, Vat, "CZ/1", new(2026, 3, 5), default);

        Assert.True(result.Success);
        Assert.Equal(("id-1", "TD01", "EUR", 122m), (result.Id, result.DocumentType, result.Currency, result.Amount));
        Assert.EndsWith("/IT-invoices?fiscal_id=" + Vat + "&direction=outgoing&document_number=CZ%2F1&issue_date=2026-03-05&limit=2", Assert.Single(handler.Calls).Url);
    }

    [Theory]
    [InlineData("", "openapi_invoice_missing")]
    [InlineData(Item + "," + Item, "openapi_ambiguous")]
    [InlineData(Item, "openapi_ambiguous")]
    public async Task FindAsync_MissingOrAmbiguousOrWrongNumber_RequiresReview(string items, string error)
    {
        var handler = new Handler(() => Json("{\"data\":[" + items + "]}"));
        var result = await Client(handler).FindAsync(Token, true, Vat, "CZ/2", new(2026, 3, 5), default);
        Assert.Equal(error, result.Error);
        Assert.False(result.Success);
        Assert.Equal("GET", Assert.Single(handler.Calls).Method);
    }

    [Fact]
    public async Task DownloadAsync_ProviderXml_PreservesOriginalFileAndIdentifiesIssuer()
    {
        var handler = new Handler(() => File(Xml));
        var result = await Client(handler).DownloadAsync(Token, true, "id-1", default);
        Assert.Equal(Xml, result.Xml);
        Assert.Equal((Vat, "CZ/1", new DateOnly(2026, 3, 5)), (result.Vat, result.Number, result.Day));
        var call = Assert.Single(handler.Calls);
        Assert.Equal(("GET", "application/xml"), (call.Method, call.ContentType));
    }

    [Theory]
    [InlineData("<!DOCTYPE foo><foo/>")]
    [InlineData("<wrong/>")]
    [InlineData("not xml")]
    public async Task DownloadAsync_InvalidXml_RefusesUntrustedFile(string xml)
    {
        var handler = new Handler(() => File(xml));
        var result = await Client(handler).DownloadAsync(Token, true, "id-1", default);
        Assert.Equal("openapi_invalid_response", result.Error);
        Assert.Null(result.Xml);
    }

    private static OpenapiSdiClient Client(Handler handler, string environment = "Testing", string? railway = null)
    {
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(x => x.EnvironmentName).Returns(environment);
        var config = new ConfigurationManager { ["RAILWAY_ENVIRONMENT_NAME"] = railway };
        return new(new HttpClient(handler), host.Object, config, NullLogger<OpenapiSdiClient>.Instance);
    }

    private static HttpResponseMessage Json(string json, int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage File(string xml) =>
        new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    private sealed record Call(string Method, string Url, string? Auth, string? ContentType, string Payload);

    private sealed class Handler(params Func<HttpResponseMessage>[] replies) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(new(request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.MediaType, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return replies[Calls.Count - 1]();
        }
    }
}
