using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.External.Sdi;

public sealed record OpenapiSdiResult(
    bool Success, string? Error = null, bool Uncertain = false, string? Id = null, string? State = null,
    string? SdiStatus = null, string? SdiId = null, string? RejectCode = null, string? Xml = null,
    string? Number = null, DateOnly? Day = null, string? Vat = null, string? DocumentType = null,
    decimal? Amount = null, string? Currency = null, string? XmlHash = null, string? SdiFileName = null)
{
    public override string ToString() => nameof(OpenapiSdiResult);
}

// Invoice 1.9.1, https://console.openapi.com/oas/it/invoice.openapi.json.
// Separate account, credentials and dispatch policy from tenant invoices and DocuEngine.
public sealed partial class OpenapiSdiClient(HttpClient http, IHostEnvironment environment, IConfiguration configuration, ILogger<OpenapiSdiClient> logger)
{
    private const string Test = "https://test.invoice.openapi.com/";
    private const string Live = "https://invoice.openapi.com/";
    private const string Invoices = "IT-invoices";
    private const string Companies = "IT-configurations";

    public static bool IsSandbox(IHostEnvironment environment, IConfiguration configuration) =>
        !environment.IsProduction() || (configuration["RAILWAY_ENVIRONMENT_NAME"] is { Length: > 0 } railway
            && !railway.Equals("production", StringComparison.OrdinalIgnoreCase));

    public Task<OpenapiSdiResult> CheckAccountAsync(string token, bool sandbox, CancellationToken ct) =>
        SendAsync(token, sandbox, HttpMethod.Get, Companies, data =>
            data.ValueKind == JsonValueKind.Array ? new(true) : Invalid(), ct);

    public Task<OpenapiSdiResult> CheckAsync(string token, bool sandbox, string vat, CancellationToken ct)
    {
        if (PlatformInvoiceXml.IssuerVat(vat) is not { } fiscalId) return Failed("openapi_invalid_issuer");
        return SendAsync(token, sandbox, HttpMethod.Get, $"{Companies}/{fiscalId}", data =>
        {
            if (PlatformInvoiceXml.IssuerVat(Text(data, "fiscal_id")) != fiscalId) return Invalid();
            if (Property(data, "active").ValueKind == JsonValueKind.False) return new(false, "openapi_issuer_inactive");
            if (Property(data, "active").ValueKind != JsonValueKind.True) return Invalid();
            return Property(data, "customer_invoice").ValueKind switch
            {
                JsonValueKind.True => new(true),
                JsonValueKind.False or JsonValueKind.Undefined => new(false, "openapi_customer_invoice_disabled"),
                _ => Invalid(),
            };
        }, ct);
    }

    public async Task<OpenapiSdiResult> ActivateAsync(string token, bool sandbox, string vat, string name, string email, CancellationToken ct)
    {
        if (PlatformInvoiceXml.IssuerVat(vat) is not { } fiscalId || string.IsNullOrWhiteSpace(name)
            || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            return new(false, "openapi_invalid_issuer");

        var current = await CheckAsync(token, sandbox, fiscalId, ct);
        // Do not change another service on an existing company, including supplier invoices and callbacks.
        var activation = current.Error switch
        {
            "openapi_issuer_missing" => await SendAsync(token, sandbox, HttpMethod.Post, Companies, _ => new(true),
                ct, new { fiscal_id = fiscalId, name = name.Trim(), email, customer_invoice = true }),
            "openapi_customer_invoice_disabled" => await SendAsync(token, sandbox, HttpMethod.Patch, $"{Companies}/{fiscalId}",
                _ => new(true), ct, new { customer_invoice = true }),
            _ => null,
        };
        if (activation is null) return current;
        // A successful POST need not contain the new customer_invoice flag. Verify the persisted company.
        return activation.Success ? await CheckAsync(token, sandbox, fiscalId, ct) : activation;
    }

    public Task<OpenapiSdiResult> ValidateAsync(string token, bool sandbox, string xml, CancellationToken ct) =>
        SendAsync(token, sandbox, HttpMethod.Post, "IT-invoices_validate", data => Property(data, "valid").ValueKind switch
        {
            JsonValueKind.True => new(true),
            JsonValueKind.False => new(false, "openapi_invalid_xml"),
            _ => Invalid(),
        }, ct, xml);

    public Task<OpenapiSdiResult> SubmitAsync(string token, bool sandbox, string xml, CancellationToken ct) =>
        SendAsync(token, sandbox, HttpMethod.Post, Invoices, ReadInvoice, ct, xml);

    public Task<OpenapiSdiResult> StatusAsync(string token, bool sandbox, string id, CancellationToken ct) =>
        !SafeId(id) ? Failed("openapi_invalid_id") :
        SendAsync(token, sandbox, HttpMethod.Get, $"{Invoices}/{id}", data =>
            Text(data, "id") == id ? ReadInvoice(data) : Invalid(), ct);

    public Task<OpenapiSdiResult> DownloadAsync(string token, bool sandbox, string id, CancellationToken ct) =>
        !SafeId(id) ? Failed("openapi_invalid_id") :
        SendAsync(token, sandbox, HttpMethod.Get, $"{Invoices}/{id}", null, ct);

    public Task<OpenapiSdiResult> FindAsync(string token, bool sandbox, string vat, string number, DateOnly day, CancellationToken ct)
    {
        if (PlatformInvoiceXml.IssuerVat(vat) is not { } fiscalId || string.IsNullOrWhiteSpace(number))
            return Failed("openapi_bad_request");

        // A lost response must be reconciled, never followed by a blind second POST. Even a previous
        // rejected revision can have this same invoice number; more than one candidate requires review.
        var path = $"{Invoices}?fiscal_id={fiscalId}&direction=outgoing&document_number={Uri.EscapeDataString(number)}" +
            $"&issue_date={day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&limit=2";
        return SendAsync(token, sandbox, HttpMethod.Get, path, data =>
        {
            if (data.ValueKind != JsonValueKind.Array) return Invalid();
            if (data.GetArrayLength() == 0) return new(false, "openapi_invoice_missing");
            if (data.GetArrayLength() != 1) return new(false, "openapi_ambiguous");
            var item = ReadInvoice(data[0]);
            return item.Success && Text(data[0], "direction") == "outgoing"
                && item.Vat == fiscalId && item.Number == number && item.Day == day
                ? item : new(false, "openapi_ambiguous");
        }, ct);
    }

    private async Task<OpenapiSdiResult> SendAsync(
        string token, bool sandbox, HttpMethod method, string path, Func<JsonElement, OpenapiSdiResult>? parse, CancellationToken ct,
        object? payload = null)
    {
        if (!sandbox && IsSandbox(environment, configuration)) return new(false, "openapi_live_forbidden");
        if (!IsValidToken(token)) return new(false, "openapi_unconfigured");
        var submitting = method == HttpMethod.Post && path == Invoices;
        using var request = new HttpRequestMessage(method, (sandbox ? Test : Live) + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(parse is null ? "application/xml" : "application/json"));
        // Openapi uses the request Content-Type even on GET to select the original XML.
        request.Content = payload switch
        {
            string xml => new StringContent(xml, Encoding.UTF8, "application/xml"),
            null when parse is null => new ByteArrayContent([]) { Headers = { ContentType = new("application/xml") } },
            null => null,
            _ => JsonContent.Create(payload),
        };

        ct.ThrowIfCancellationRequested();
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Openapi Invoice {Operation} returned {Status}", method.Method, (int)response.StatusCode);
                return HttpFailure(path, response.StatusCode, submitting);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (parse is null) return ReadXml(bytes, response.Content.Headers.ContentType?.MediaType);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (Property(root, "success").ValueKind == JsonValueKind.False) return Invalid(submitting);
            var result = parse(Property(root, "data"));
            return submitting && !result.Success ? result with { Uncertain = true } : result;
        }
        catch (OperationCanceledException) when (submitting || !ct.IsCancellationRequested)
        {
            return new(false, "openapi_timeout", submitting);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or XmlException or DecoderFallbackException)
        {
            // Neither the provider's error text nor the request URL (which can include VAT) belongs in logs.
            logger.LogWarning("Openapi Invoice {Operation} failed ({Reason})", method.Method, ex.GetType().Name);
            return ex is HttpRequestException or IOException ? new(false, "openapi_unavailable", submitting) : Invalid(submitting);
        }
    }

    private static OpenapiSdiResult HttpFailure(string path, HttpStatusCode status, bool submitting)
    {
        var error = status switch
        {
            HttpStatusCode.Unauthorized => "openapi_unauthorized",
            HttpStatusCode.Forbidden => "openapi_forbidden",
            HttpStatusCode.PaymentRequired => "openapi_credit",
            HttpStatusCode.TooManyRequests => "openapi_rate_limited",
            HttpStatusCode.NotFound when path.StartsWith(Companies, StringComparison.Ordinal) => "openapi_issuer_missing",
            HttpStatusCode.NotFound => "openapi_invoice_missing",
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity when path.StartsWith(Invoices, StringComparison.Ordinal) => "openapi_invalid_xml",
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => "openapi_bad_request",
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => "openapi_timeout",
            _ => "openapi_unavailable",
        };
        return new(false, error, submitting && error is "openapi_unavailable" or "openapi_timeout");
    }

    private static OpenapiSdiResult ReadInvoice(JsonElement data)
    {
        var id = Text(data, "id");
        var direction = Text(data, "direction");
        var state = Text(data, "state")?.ToUpperInvariant();
        if (!SafeId(id) || direction is not (null or "outgoing") || state is not (null or "NEW" or "SENT" or "DONE" or "ERROR"))
            return Invalid();

        var details = Property(data, "details");
        var status = Text(details, "sdi_status")?.ToUpperInvariant();
        if (status is not ("BOOKED" or "SENT" or "DELIVERED" or "NOT_DELIVERED" or "ACCEPTED" or "REJECTED" or "TERMS_EXPIRED" or "ERROR"))
            status = null;
        var rejection = state == "ERROR" ? RejectionCode().Match(Text(details, "sdi_message") ?? "").Value : null;
        var sdiId = Text(details, "sdi_id");
        var fileName = Text(details, "sdi_filename");
        var issueDate = Text(data, "issue_date") ?? Text(details, "invoice_date");
        var party = Text(data, "type") == "TD17" ? "recipient" : "sender";
        var vat = Text(data, "fiscal_id") ?? Text(Property(data, party), "vat_id");
        var amount = Property(data, "total_amount_including_tax");
        if (amount.ValueKind != JsonValueKind.Number) amount = Property(data, "total_gross_amount");
        return new(true, Id: id, State: state, SdiStatus: status, SdiId: sdiId is { Length: <= 64 } && SafeId(sdiId) ? sdiId : null,
            SdiFileName: fileName is { Length: <= 128 } && SdiFileName().IsMatch(fileName) ? fileName : null,
            RejectCode: rejection is { Length: 5 } ? rejection : null, Number: Text(data, "document_number"),
            Day: DateOnly.TryParseExact(issueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null,
            Vat: PlatformInvoiceXml.IssuerVat(vat), DocumentType: Text(data, "type"),
            Amount: amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var total) ? total : null,
            Currency: Text(data, "currency"));
    }

    private static OpenapiSdiResult ReadXml(byte[] bytes, string? mediaType)
    {
        if (mediaType is not ("application/xml" or "text/xml")) return Invalid();
        return ReadInvoiceXml(new UTF8Encoding(false, true).GetString(bytes));
    }

    internal static OpenapiSdiResult ReadInvoiceXml(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF')), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 4 * 1024 * 1024,
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != XName.Get("FatturaElettronica", FatturaPaSchemaProvider.FatturaPaNamespace)) return Invalid();
        var body = root.Elements("FatturaElettronicaBody").ToList();
        if (body.Count != 1) return Invalid();
        var info = body[0].Element("DatiGenerali")?.Element("DatiGeneraliDocumento");
        var type = (string?)info?.Element("TipoDocumento");
        // On self-billed documents the authorized Italian VAT number is the buyer's, not the foreign seller's.
        var issuerNode = type == "TD17" ? "CessionarioCommittente" : "CedentePrestatore";
        var header = root.Element("FatturaElettronicaHeader");
        var vat = header?.Element(issuerNode)?.Element("DatiAnagrafici")?.Element("IdFiscaleIVA");
        if (vat is null || (string?)vat.Element("IdPaese") != "IT" || PlatformInvoiceXml.IssuerVat((string?)vat.Element("IdCodice")) is not { } issuer
            || info is null || (string?)info.Element("Numero") is not { Length: > 0 } number
            || !DateOnly.TryParseExact((string?)info.Element("Data"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return Invalid();
        // Openapi rewrites only the transmitter and file sequence and may sign the XML.
        // Match every other field, including recipient routing, without storing another copy of personal data.
        var routing = header!.Element("DatiTrasmissione");
        routing?.Elements("IdTrasmittente").Remove();
        routing?.Elements("ProgressivoInvio").Remove();
        root.Elements(XName.Get("Signature", "http://www.w3.org/2000/09/xmldsig#")).Remove();
        var canonical = string.Concat(root.Elements().Select(element => element.ToString(SaveOptions.DisableFormatting)));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return new(true, Xml: xml, Vat: issuer, Number: number, Day: day, DocumentType: type,
            Currency: (string?)info.Element("Divisa"), XmlHash: hash);
    }

    internal static bool IsValidToken(string token) => token is { Length: > 0 and <= 8192 } && BearerToken().IsMatch(token);

    private static bool SafeId(string? id) =>
        id is { Length: > 0 and <= 128 } && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static Task<OpenapiSdiResult> Failed(string code) => Task.FromResult(new OpenapiSdiResult(false, code));

    private static OpenapiSdiResult Invalid(bool uncertain = false) => new(false, "openapi_invalid_response", uncertain);

    [GeneratedRegex(@"\A[a-zA-Z0-9._~+/-]+=*\z", RegexOptions.CultureInvariant)]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"\b[0-9]{5}\b", RegexOptions.CultureInvariant)]
    private static partial Regex RejectionCode();

    [GeneratedRegex(@"\A[A-Z]{2}[A-Z0-9]{1,28}_[A-Z0-9]{1,5}\.xml(?:\.p7m)?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SdiFileName();
}
