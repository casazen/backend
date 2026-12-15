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

public sealed class OpenapiStorageClientTests
{
    private const string Token = "test.storage";
    private const string Vat = "01234567897";
    private const string Id = "29a9398c-3325-45d0-b388-9499d49a5e87";
    private const string FileName = "IT01234567897_01234.xml";
    private const string SdiId = "102030405";
    private const string Xml = "<invoice>è</invoice>";
    private const string Registry = "https://test.sdi.openapi.it/business_registry_configurations";
    private const string Active = """
        {"success":true,"data":{"fiscal_id":"01234567897","active":true,"apply_legal_storage":true,"legal_storage_paid_until":"2099-12-31"}}
        """;
    private const string Disabled = """
        {"data":{"fiscal_id":"01234567897","active":true,"email":"staff@example.test","apply_signature":true,"apply_legal_storage":false}}
        """;
    private const string Stored = """
        {"success":true,"data":{"uuid":"29a9398c-3325-45d0-b388-9499d49a5e87","type":0,
          "sender":{"business_vat_number_country":"IT","business_vat_number_code":"01234567897"},
          "sdi_file_name":"IT01234567897_01234.xml","sdi_file_id":"102030405","legally_stored":true,
          "preserved_document":{"object_type":"customer-invoice","object_id":"29a9398c-3325-45d0-b388-9499d49a5e87",
            "status":"stored","preserved_object_id":"archive-123","receipt_received_at":"2026-02-02T11:59:24+01:00"}}}
        """;

    [Theory]
    [InlineData("Development", "production")]
    [InlineData("Production", "test")]
    [InlineData("Testing", null)]
    public async Task ImportAsync_OutsideProduction_RefusesLiveEndpoint(string environment, string? railway)
    {
        var handler = new Handler();
        var result = await Client(handler, environment, railway).ImportAsync(Token, false, Xml, FileName, SdiId, default);
        Assert.Equal("storage_live_forbidden", result.Error);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Client_InvalidParameters_RefusesRequests()
    {
        var handler = new Handler();
        var client = Client(handler);
        Assert.Equal("storage_unconfigured", (await client.CheckAsync("bad\nheader", true, Vat, default)).Error);
        Assert.Equal("storage_invalid_issuer", (await client.CheckAsync(Token, true, "../vat", default)).Error);
        Assert.Equal("storage_invalid_id", (await client.StatusAsync(Token, true, "../id", Vat, FileName, SdiId, default)).Error);
        Assert.Equal("storage_bad_request", (await client.ImportAsync(Token, true, Xml, "../bad.xml", SdiId, default)).Error);
        Assert.Equal("storage_bad_request", (await client.ImportAsync(Token, true, Xml, FileName, "", default)).Error);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public void StorageCurrent_AnnualFeeAppliesFromJanuary2027_CoversWholeCalendarYear()
    {
        Assert.True(OpenapiStorageClient.StorageCurrent(null, 2026));
        Assert.False(OpenapiStorageClient.StorageCurrent(null, 2027));
        Assert.False(OpenapiStorageClient.StorageCurrent(new DateOnly(2027, 12, 30), 2027));
        Assert.True(OpenapiStorageClient.StorageCurrent(new DateOnly(2027, 12, 31), 2027));
        Assert.False(OpenapiStorageClient.StorageCurrent(new DateOnly(2027, 12, 31), 2028));
    }

    [Fact]
    public async Task CheckAsync_ActiveIssuer_ReturnsCoverageAndUsesOnlyStorageAccount()
    {
        var handler = new Handler(() => Json(Active));
        var result = await Client(handler, "Production", "production").CheckAsync(Token, false, "IT" + Vat, default);
        Assert.True(result.Success);
        Assert.Equal(new DateOnly(2099, 12, 31), result.PaidUntil);
        var call = Assert.Single(handler.Calls);
        Assert.Equal(("GET", "https://sdi.openapi.it/business_registry_configurations/" + Vat), (call.Method, call.Url));
        Assert.Equal($"Bearer {Token}", call.Auth);
    }

    [Theory]
    [InlineData(404, "{}", "POST")]
    [InlineData(200, Disabled, "PATCH")]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":true,"email":"staff@example.test","apply_legal_storage":false,"legal_storage_disabled_reason":"fee_not_paid"}}""", "PATCH")]
    public async Task ActivateAsync_MissingOrDisabled_ChangesOnlyStorageOnExistingCompany(int status, string initial, string method)
    {
        var handler = new Handler(() => Json(initial, status), () => Json(Active));
        var result = await Client(handler).ActivateAsync(Token, true, Vat, "Example", "staff@example.test", default);
        Assert.True(result.Success);
        Assert.Equal(new[] { "GET", method }, handler.Calls.Select(c => c.Method));
        var write = handler.Calls[1];
        Assert.Equal(Registry + (method == "PATCH" ? "/" + Vat : ""), write.Url);
        using var payload = JsonDocument.Parse(write.Payload);
        var body = payload.RootElement;
        Assert.True(body.GetProperty("apply_legal_storage").GetBoolean());
        Assert.Equal(method == "PATCH" ? 1 : 5, body.EnumerateObject().Count());
        if (method == "POST")
        {
            Assert.False(body.GetProperty("apply_signature").GetBoolean());
            Assert.Equal(Vat, body.GetProperty("fiscal_id").GetString());
            Assert.Equal("Example", body.GetProperty("name").GetString());
            Assert.Equal("staff@example.test", body.GetProperty("email").GetString());
        }
    }

    [Theory]
    [InlineData(200, Active, null)]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":true,"apply_legal_storage":false,"email":"previous@example.test"}}""", "storage_email_mismatch")]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":true,"apply_legal_storage":false}}""", "storage_email_mismatch")]
    [InlineData(200, """{"data":{"fiscal_id":"11111111111","active":true,"apply_legal_storage":false}}""", "storage_mismatch")]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":false,"apply_legal_storage":false}}""", "storage_issuer_inactive")]
    [InlineData(200, """{"data":{"fiscal_id":"01234567897","active":true}}""", "storage_invalid_response")]
    [InlineData(401, "{}", "storage_unauthorized")]
    [InlineData(402, "{}", "storage_credit")]
    [InlineData(403, "{}", "storage_forbidden")]
    public async Task ActivateAsync_AlreadyActiveOrLookupFailed_DoesNotMutate(int status, string initial, string? error)
    {
        var handler = new Handler(() => Json(initial, status));
        var result = await Client(handler).ActivateAsync(Token, true, Vat, "Example", "staff@example.test", default);
        Assert.Equal(error, result.Error);
        Assert.Equal("GET", Assert.Single(handler.Calls).Method);
    }

    [Theory]
    [InlineData(200, Disabled, "storage_disabled")]
    [InlineData(200, """{"success":true}""", "storage_invalid_response")]
    [InlineData(200, """{"data":{"fiscal_id":"11111111111","active":true,"apply_legal_storage":true}}""", "storage_mismatch")]
    [InlineData(402, """{"message":"sensitive details"}""", "storage_credit")]
    public async Task ActivateAsync_UnconfirmedUpdate_DoesNotReportSuccess(int status, string reply, string error)
    {
        var handler = new Handler(() => Json(Disabled), () => Json(reply, status));
        var result = await Client(handler).ActivateAsync(Token, true, Vat, "Example", "staff@example.test", default);
        Assert.False(result.Success);
        Assert.Equal(error, result.Error);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task ImportAsync_OriginalXml_OnlyImportsWithoutSendingAndWaitsForReceipt()
    {
        var handler = new Handler(() => Json(JsonSerializer.Serialize(new { uuid = Id }), 201));
        var result = await Client(handler).ImportAsync(Token, true, Xml, FileName, SdiId, default);
        Assert.Equal(new StorageResponse(true, Id: Id, Status: "pending"), result);
        var call = Assert.Single(handler.Calls);
        Assert.Equal(("POST", "https://test.sdi.openapi.it/customer_invoice_imports_legal_storage"), (call.Method, call.Url));
        using var payload = JsonDocument.Parse(call.Payload);
        var body = payload.RootElement;
        Assert.Equal(3, body.EnumerateObject().Count());
        Assert.Equal(Xml, Encoding.UTF8.GetString(body.GetProperty("invoice").GetBytesFromBase64()));
        Assert.Equal(FileName, body.GetProperty("invoice_file_name").GetString());
        Assert.Equal(SdiId, body.GetProperty("sdi_id").GetString());
    }

    [Theory]
    [InlineData(201, """{"uuid":"not-a-uuid"}""", "storage_invalid_response", true)]
    [InlineData(201, "invalid body", "storage_invalid_response", true)]
    [InlineData(402, "{}", "storage_credit", false)]
    [InlineData(502, "{}", "storage_unavailable", true)]
    [InlineData(504, "{}", "storage_timeout", true)]
    [InlineData(0, "", "storage_timeout", true)]
    public async Task ImportAsync_Failure_NeverRetriesAndFlagsAmbiguousOutcome(int status, string body, string error, bool uncertain)
    {
        var handler = new Handler(() => status == 0 ? throw new TaskCanceledException() : Json(body, status));
        var result = await Client(handler).ImportAsync(Token, true, Xml, FileName, SdiId, default);
        Assert.Equal(new StorageResponse(false, error, uncertain), result);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task StatusAsync_StoredWithReceipt_ReturnsLegalReferenceAndUtcTime()
    {
        var handler = new Handler(() => Json(Stored));
        var result = await Client(handler).StatusAsync(Token, true, Id, Vat, FileName, SdiId, default);
        Assert.True(result.Success);
        Assert.Equal("stored", result.Status);
        Assert.Equal("archive-123", result.Reference);
        Assert.Equal(new DateTime(2026, 2, 2, 10, 59, 24, DateTimeKind.Utc), result.StoredAt);
        Assert.Equal(DateTimeKind.Utc, result.StoredAt?.Kind);
        Assert.DoesNotContain("archive-123", result.ToString());
        var call = Assert.Single(handler.Calls);
        Assert.Equal(("GET", "https://test.sdi.openapi.it/invoices/" + Id), (call.Method, call.Url));
    }

    [Theory]
    [InlineData("to_be_stored", "pending")]
    [InlineData("SENT", "pending")]
    [InlineData("ERROR", "error")]
    public async Task StatusAsync_NoConfirmedReceipt_NeverReturnsLegalReference(string providerStatus, string status)
    {
        var handler = new Handler(() => Json(Stored.Replace("\"stored\"", $"\"{providerStatus}\"")));
        var result = await Client(handler).StatusAsync(Token, true, Id, Vat, FileName, SdiId, default);
        Assert.Equal(status, result.Status);
        Assert.Equal(status == "pending", result.Success);
        Assert.Null(result.Reference);
        Assert.Null(result.StoredAt);
    }

    [Theory]
    [InlineData(Id, "54c48abe-94ed-4466-a80e-db7f697d68a9")]
    [InlineData("business_vat_number_code", "other")]
    [InlineData("IT01234567897_01234.xml", "other.xml")]
    [InlineData(SdiId, "999")]
    [InlineData("customer-invoice", "supplier-invoice")]
    [InlineData("object_id\":\"29a9398c", "object_id\":\"39a9398c")]
    [InlineData("archive-123", "")]
    [InlineData("receipt_received_at", "missing")]
    [InlineData("2026-02-02T11:59:24+01:00", "2026-02-02T11:59:24")]
    [InlineData("legally_stored\":true", "legally_stored\":false")]
    public async Task StatusAsync_MismatchedOrIncompleteEvidence_RejectsReceipt(string expected, string replacement)
    {
        var handler = new Handler(() => Json(Stored.Replace(expected, replacement)));
        var result = await Client(handler).StatusAsync(Token, true, Id, Vat, FileName, SdiId, default);
        Assert.False(result.Success);
        Assert.Null(result.Reference);
        Assert.Null(result.StoredAt);
    }

    [Theory]
    [InlineData("<?xml version=\"1.0\"?><invoice>è</invoice>", "application/xml", null)]
    [InlineData("<invoice>other</invoice>", "application/xml", "storage_mismatch")]
    [InlineData("<!DOCTYPE invoice><invoice>è</invoice>", "application/xml", "storage_invalid_response")]
    [InlineData(Xml, "text/html", "storage_invalid_response")]
    public async Task VerifyOriginalAsync_Reconciliation_OnlyAcceptsMatchingXml(string body, string contentType, string? error)
    {
        var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        });
        var result = await Client(handler).VerifyOriginalAsync(Token, true, Id, Xml, default);
        Assert.Equal(error is null, result.Success);
        Assert.Equal(error, result.Error);
        var call = Assert.Single(handler.Calls);
        Assert.Equal(("GET", "https://test.sdi.openapi.it/invoices_download/" + Id), (call.Method, call.Url));
        Assert.Equal("application/xml", call.Accept);
    }

    private static OpenapiStorageClient Client(Handler handler, string environment = "Testing", string? railway = null)
    {
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(x => x.EnvironmentName).Returns(environment);
        var config = new ConfigurationManager { ["RAILWAY_ENVIRONMENT_NAME"] = railway };
        return new(new HttpClient(handler), host.Object, config, NullLogger<OpenapiStorageClient>.Instance);
    }

    private static HttpResponseMessage Json(string json, int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed record Call(string Method, string Url, string? Auth, string Payload, string? Accept);

    private sealed class Handler(params Func<HttpResponseMessage>[] replies) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(new(request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Headers.Accept.Single().MediaType));
            return replies[Calls.Count - 1]();
        }
    }
}
