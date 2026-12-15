using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Services;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External.Sdi;

/// <summary>Credentials and pinned receipt verification key of the contracted preservation gateway, separate from the SDI intermediary.</summary>
public sealed class SdiPreservationOptions
{
    public bool Enabled { get; set; }
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? ReceiptPublicKeyPem { get; set; }

    public bool IsConfigured
    {
        get
        {
            if (!Enabled || string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ReceiptPublicKeyPem)
                || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps
                || address.UserInfo.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0
                || !ReceiptPublicKeyPem.Contains("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
                return false;

            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(ReceiptPublicKeyPem);
                return rsa.KeySize >= 2048;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                return false;
            }
        }
    }
}

/// <summary>CasaZen's contract with a preservation gateway. Invoicetronic has no compliant archive.
/// A pending deposit never counts as preserved. A retry reads the existing deposit first.</summary>
public sealed class SdiPreservationClient(HttpClient http, IOptions<SdiPreservationOptions> options)
{
    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<string?> PreserveAsync(
        SdiDocumentSubmission submission, string transmissionId, Func<CancellationToken, Task<byte[]>> readNotification, CancellationToken ct)
    {
        if (!IsConfigured)
            return null;

        var address = new Uri($"{options.Value.BaseUrl!.TrimEnd('/')}/documents/{submission.DocumentId:N}");
        var xml = Encoding.UTF8.GetBytes(submission.Xml);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));
        using var lookup = Request(HttpMethod.Get, address);
        using var found = await http.SendAsync(lookup, ct);
        if (found.StatusCode != HttpStatusCode.NotFound)
            return await VerifyAsync(found, submission, transmissionId, hash, ct);

        var notification = await readNotification(ct);
        using var deposit = Request(HttpMethod.Put, address);
        deposit.Headers.Add("Idempotency-Key", submission.DocumentId.ToString("N"));
        deposit.Content = JsonContent.Create(new
        {
            submission.OrgId,
            submission.DocumentId,
            submission.IssuerProfileId,
            submission.IssuerFiscalId,
            submission.FileName,
            transmissionId,
            xml,
            sha256 = hash,
            sdiNotification = notification,
        });
        using var result = await http.SendAsync(deposit, ct);
        return await VerifyAsync(result, submission, transmissionId, hash, ct);
    }

    private HttpRequestMessage Request(HttpMethod method, Uri address)
    {
        var request = new HttpRequestMessage(method, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ApiKey!.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<string?> VerifyAsync(HttpResponseMessage response, SdiDocumentSubmission submission, string transmissionId, string hash, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Accepted)
            return null;
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
            throw new SdiProviderException("preservation", (int)response.StatusCode);

        try
        {
            var receipt = await response.Content.ReadFromJsonAsync<Receipt>(ct);
            return VerifyReceipt(receipt, submission, transmissionId, hash, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // Never propagate the malformed provider body or its signature to a queue or a log.
            throw new SdiProviderException("preservation-proof", (int)response.StatusCode);
        }
    }

    private string VerifyReceipt(Receipt? receipt, SdiDocumentSubmission submission, string transmissionId, string hash, int statusCode)
    {
        if (receipt is not { Status: "preserved", Reference.Length: > 0 and <= 200, Signature.Length: > 0 and <= 2048 }
            || receipt.Reference.Any(ch => !char.IsAsciiLetterOrDigit(ch) && !"._:/-".Contains(ch))
            || receipt.DocumentId != submission.DocumentId || receipt.OrgId != submission.OrgId
            || receipt.TransmissionId != transmissionId || receipt.Sha256 != hash)
            throw new SdiProviderException("preservation-proof", statusCode);

        var signed = $"casazen-preservation-v1\npreserved\n{receipt.OrgId:N}\n{receipt.DocumentId:N}\n{transmissionId}\n{hash}\n{receipt.Reference}";
        using var rsa = RSA.Create();
        rsa.ImportFromPem(options.Value.ReceiptPublicKeyPem!);
        if (!rsa.VerifyData(Encoding.UTF8.GetBytes(signed), Convert.FromBase64String(receipt.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new SdiProviderException("preservation-signature", statusCode);

        return receipt.Reference;
    }

    private sealed record Receipt(Guid OrgId, Guid DocumentId, string TransmissionId, string Sha256, string Status, string Reference, string Signature);
}
