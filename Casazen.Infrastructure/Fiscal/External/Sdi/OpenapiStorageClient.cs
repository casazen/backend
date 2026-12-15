using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.External.Sdi;

public sealed record StorageResponse(
    bool Success, string? Error = null, bool Uncertain = false, string? Id = null, string? Status = null,
    string? Reference = null, DateTime? StoredAt = null, DateOnly? PaidUntil = null)
{
    public override string ToString() => nameof(StorageResponse);
}

// SDI 1.2.1, https://console.openapi.com/oas/it/sdi.openapi.json. Import only already transmitted sales invoices.
public sealed class OpenapiStorageClient(HttpClient http, IHostEnvironment environment, IConfiguration configuration, ILogger<OpenapiStorageClient> logger)
{
    private const string Test = "https://test.sdi.openapi.it/";
    private const string Live = "https://sdi.openapi.it/";
    private const string Registry = "business_registry_configurations";
    private const string Import = "customer_invoice_imports_legal_storage";

    public Task<StorageResponse> CheckAsync(string token, bool sandbox, string vat, CancellationToken ct) =>
        PlatformInvoiceXml.IssuerVat(vat) is { } fiscalId
            ? SendAsync(token, sandbox, HttpMethod.Get, $"{Registry}/{fiscalId}", data => ReadRegistry(data, fiscalId), ct)
            : Task.FromResult(new StorageResponse(false, "storage_invalid_issuer"));

    public async Task<StorageResponse> ActivateAsync(string token, bool sandbox, string vat, string name, string email, CancellationToken ct)
    {
        if (PlatformInvoiceXml.IssuerVat(vat) is not { } fiscalId || string.IsNullOrWhiteSpace(name)
            || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            return new(false, "storage_invalid_issuer");

        var path = $"{Registry}/{fiscalId}";
        var canPatch = false;
        var current = await SendAsync(token, sandbox, HttpMethod.Get, path, data =>
        {
            var result = ReadRegistry(data, fiscalId);
            // A transport-level 402 alone does not identify a company or authorize a billable PATCH.
            if (result.Error is "storage_disabled" or "storage_credit")
            {
                // PATCH cannot update the registered mailbox used to deliver access to the archive.
                if (!string.Equals(Text(data, "email")?.Trim(), email, StringComparison.OrdinalIgnoreCase))
                    return new(false, "storage_email_mismatch");
                canPatch = true;
            }
            return result;
        }, ct);
        if (canPatch)
            return await SendAsync(token, sandbox, HttpMethod.Patch, path, data => ReadRegistry(data, fiscalId), ct,
                new { apply_legal_storage = true });
        if (current.Error != "storage_issuer_missing") return current;

        return await SendAsync(token, sandbox, HttpMethod.Post, Registry, data => ReadRegistry(data, fiscalId), ct,
            new { fiscal_id = fiscalId, name = name.Trim(), email, apply_signature = false, apply_legal_storage = true });
    }

    public Task<StorageResponse> ImportAsync(string token, bool sandbox, string xml, string fileName, string sdiId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(xml) || !ValidMetadata(fileName, sdiId))
            return Task.FromResult(new StorageResponse(false, "storage_bad_request"));

        return SendAsync(token, sandbox, HttpMethod.Post, Import, data =>
            Uuid(Text(data, "uuid"), out var uuid)
                ? new(true, Id: uuid.ToString("D"), Status: "pending")
                : Invalid(), ct,
            new { invoice = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)), invoice_file_name = fileName, sdi_id = sdiId });
    }

    public Task<StorageResponse> StatusAsync(string token, bool sandbox, string id, string vat, string fileName, string sdiId, CancellationToken ct)
    {
        if (!Uuid(id, out var uuid)) return Task.FromResult(new StorageResponse(false, "storage_invalid_id"));
        if (PlatformInvoiceXml.IssuerVat(vat) is not { } fiscalId) return Task.FromResult(new StorageResponse(false, "storage_invalid_issuer"));
        if (!ValidMetadata(fileName, sdiId)) return Task.FromResult(new StorageResponse(false, "storage_bad_request"));

        return SendAsync(token, sandbox, HttpMethod.Get, $"invoices/{uuid:D}",
            data => ReadStatus(data, uuid, fiscalId, fileName, sdiId), ct);
    }

    public Task<StorageResponse> VerifyOriginalAsync(string token, bool sandbox, string id, string xml, CancellationToken ct)
    {
        if (!Uuid(id, out var uuid)) return Task.FromResult(new StorageResponse(false, "storage_invalid_id"));
        if (string.IsNullOrWhiteSpace(xml)) return Task.FromResult(new StorageResponse(false, "storage_bad_request"));
        return SendAsync(token, sandbox, HttpMethod.Get, $"invoices_download/{uuid:D}", null, ct, originalXml: xml);
    }

    private static XDocument ReadXml(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF')), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 4 * 1024 * 1024,
        });
        return XDocument.Load(reader);
    }

    // The annual fee starts on 1 January 2027, per fiscal ID and calendar year.
    internal static bool StorageCurrent(DateOnly? paidUntil, int year) =>
        year < 2027 || paidUntil >= new DateOnly(year, 12, 31);

    private static StorageResponse ReadRegistry(JsonElement data, string fiscalId)
    {
        if (data.ValueKind != JsonValueKind.Object) return Invalid();
        if (PlatformInvoiceXml.IssuerVat(Text(data, "fiscal_id")) != fiscalId) return Mismatch();
        var active = Property(data, "active").ValueKind;
        if (active == JsonValueKind.False) return new(false, "storage_issuer_inactive");
        var enabled = Property(data, "apply_legal_storage").ValueKind;
        if (active != JsonValueKind.True || enabled is not (JsonValueKind.True or JsonValueKind.False)) return Invalid();

        DateOnly? paidUntil = null;
        if (Property(data, "legal_storage_paid_until").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (!DateOnly.TryParseExact(Text(data, "legal_storage_paid_until"), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return Invalid();
            paidUntil = date;
        }

        var reason = Text(data, "legal_storage_disabled_reason");
        if (reason == "fee_not_paid") return new(false, "storage_credit", PaidUntil: paidUntil);
        if (enabled == JsonValueKind.False || reason is not null) return new(false, "storage_disabled", PaidUntil: paidUntil);
        if (!StorageCurrent(paidUntil, TimeProvider.System.TodayInRomeAsDateOnly().Year))
            return new(false, "storage_credit", PaidUntil: paidUntil);
        return new(true, PaidUntil: paidUntil);
    }

    private static StorageResponse ReadStatus(JsonElement data, Guid uuid, string vat, string fileName, string sdiId)
    {
        var sender = Property(data, "sender");
        var type = Property(data, "type");
        if (!Uuid(Text(data, "uuid"), out var actual) || actual != uuid
            || type.ValueKind != JsonValueKind.Undefined && (type.ValueKind != JsonValueKind.Number || !type.TryGetInt32(out var direction) || direction != 0)
            || Text(sender, "business_vat_number_country") is not (null or "IT")
            || PlatformInvoiceXml.IssuerVat(Text(sender, "business_vat_number_code")) != vat
            || Text(data, "sdi_file_name") != fileName || Text(data, "sdi_file_id") != sdiId)
            return Mismatch();

        var receipt = Property(data, "preserved_document");
        var id = uuid.ToString("D");
        if (receipt.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new(true, Id: id, Status: "pending");
        if (Text(receipt, "object_type") is not (null or "customer-invoice" or "customer invoice")
            || Text(receipt, "object_id") is { } objectId && (!Uuid(objectId, out var owner) || owner != uuid))
            return Mismatch();

        switch (Text(receipt, "status")?.ToLowerInvariant())
        {
            case "to_be_stored":
            case "sent":
                return new(true, Id: id, Status: "pending");
            case "error":
                return new(false, "storage_failed", Id: id, Status: "error");
            case "stored":
                var reference = Text(receipt, "preserved_object_id");
                var timestamp = Property(receipt, "receipt_received_at");
                if (Property(data, "legally_stored").ValueKind == JsonValueKind.False || !SafeId(reference)
                    || timestamp.ValueKind != JsonValueKind.String || !timestamp.TryGetDateTimeOffset(out var received)
                    || timestamp.GetString() is not { } date || !(date.EndsWith('Z') || date.Length >= 25 && date[^6] is '+' or '-'))
                    return Invalid();
                return new(true, Id: id, Status: "stored", Reference: reference, StoredAt: received.UtcDateTime);
            default:
                return Invalid();
        }
    }

    private async Task<StorageResponse> SendAsync(
        string token, bool sandbox, HttpMethod method, string path, Func<JsonElement, StorageResponse>? parse, CancellationToken ct,
        object? payload = null, string? originalXml = null)
    {
        if (!sandbox && OpenapiSdiClient.IsSandbox(environment, configuration)) return new(false, "storage_live_forbidden");
        if (!OpenapiSdiClient.IsValidToken(token)) return new(false, "storage_unconfigured");
        using var request = new HttpRequestMessage(method, (sandbox ? Test : Live) + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(originalXml is null ? "application/json" : "application/xml"));
        if (payload is not null) request.Content = JsonContent.Create(payload);
        if (path == Import) request.Headers.Add("X-DisableEndpoints", "true");
        var writing = method != HttpMethod.Get;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Openapi storage {Operation} returned {Status}", method.Method, (int)response.StatusCode);
                return HttpFailure(path, response.StatusCode, writing);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (parse is null)
            {
                if (originalXml is null || response.Content.Headers.ContentType?.MediaType is not ("application/xml" or "text/xml"))
                    return Invalid();
                var downloaded = new UTF8Encoding(false, true).GetString(bytes);
                return XNode.DeepEquals(ReadXml(originalXml), ReadXml(downloaded)) ? new(true) : Mismatch();
            }
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (Property(root, "success").ValueKind is not (JsonValueKind.True or JsonValueKind.Undefined))
                return Invalid(writing);
            // The import's 201 schema exposes uuid directly. Registry and invoice lookups use the data envelope.
            var data = Property(root, "data");
            var result = parse(path == Import && data.ValueKind == JsonValueKind.Undefined ? root : data);
            return writing && result.Error is "storage_invalid_response" or "storage_mismatch"
                ? result with { Uncertain = true } : result;
        }
        catch (OperationCanceledException) when (writing || !ct.IsCancellationRequested)
        {
            return new(false, "storage_timeout", writing);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or XmlException or DecoderFallbackException)
        {
            logger.LogWarning("Openapi storage {Operation} failed ({Reason})", method.Method, ex.GetType().Name);
            return ex is HttpRequestException or IOException ? new(false, "storage_unavailable", writing) : Invalid(writing);
        }
    }

    private static StorageResponse HttpFailure(string path, HttpStatusCode status, bool writing)
    {
        var error = status switch
        {
            HttpStatusCode.Unauthorized => "storage_unauthorized",
            HttpStatusCode.Forbidden => "storage_forbidden",
            HttpStatusCode.PaymentRequired => "storage_credit",
            HttpStatusCode.TooManyRequests => "storage_rate_limited",
            HttpStatusCode.NotFound when path.StartsWith(Registry, StringComparison.Ordinal) => "storage_issuer_missing",
            HttpStatusCode.NotFound => "storage_invoice_missing",
            HttpStatusCode.Conflict => "storage_conflict",
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => "storage_bad_request",
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => "storage_timeout",
            _ => "storage_unavailable",
        };
        return new(false, error, writing && error is "storage_unavailable" or "storage_timeout" or "storage_conflict");
    }

    private static bool ValidMetadata(string fileName, string sdiId) => SafeId(sdiId)
        && fileName is { Length: > 4 and <= 255 } && fileName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        && (fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".xml.p7m", StringComparison.OrdinalIgnoreCase));

    private static bool SafeId(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool Uuid(string? value, out Guid uuid) =>
        Guid.TryParseExact(value, "D", out uuid) && value!.Length == 36 && uuid != Guid.Empty;

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static StorageResponse Invalid(bool uncertain = false) => new(false, "storage_invalid_response", uncertain);
    private static StorageResponse Mismatch() => new(false, "storage_mismatch");
}
