using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External;

public sealed record WhatsAppDownloadedMedia(byte[] Content, string ContentType);

public enum WhatsAppMediaOutcome { Downloaded, Gone, Unavailable }

public sealed class WhatsAppMediaClient(HttpClient http, IOptions<WhatsAppHubOptions> options)
{
    public async Task<(WhatsAppMediaOutcome Outcome, WhatsAppDownloadedMedia? Media)> DownloadAsync(
        string numberId, WhatsAppHubNumber number, string mediaId, CancellationToken ct)
    {
        if (mediaId.Length is 0 or > 128 || !mediaId.All(char.IsAsciiLetterOrDigit))
            return (WhatsAppMediaOutcome.Gone, null);

        var proof = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.Value.AppSecret), Encoding.UTF8.GetBytes(number.AccessToken)));
        try
        {
            string? address;
            string? mimeType;
            using (var lookup = new HttpRequestMessage(HttpMethod.Get,
                $"{options.Value.ApiVersion}/{mediaId}?phone_number_id={Uri.EscapeDataString(numberId)}&appsecret_proof={proof}"))
            {
                lookup.Headers.Authorization = new AuthenticationHeaderValue("Bearer", number.AccessToken);
                using var response = await http.SendAsync(lookup, ct);
                if (!response.IsSuccessStatusCode)
                    return (Classify(response), null);
                using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                address = Word(json.RootElement, "url");
                mimeType = Word(json.RootElement, "mime_type");
            }

            if (!IsMetaMediaAddress(address, out var uri))
                return (WhatsAppMediaOutcome.Unavailable, null);

            using var download = new HttpRequestMessage(HttpMethod.Get, uri);
            download.Headers.Authorization = new AuthenticationHeaderValue("Bearer", number.AccessToken);
            using var file = await http.SendAsync(download, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!file.IsSuccessStatusCode)
                return (Classify(file), null);
            if (file.Content.Headers.ContentLength > WhatsAppMediaRules.MaxBytes)
                return (WhatsAppMediaOutcome.Gone, null);

            await using var stream = await file.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > WhatsAppMediaRules.MaxBytes)
                    return (WhatsAppMediaOutcome.Gone, null);
                buffer.Write(chunk, 0, read);
            }

            var contentType = WhatsAppMediaRules.ContentTypeOf(mimeType ?? file.Content.Headers.ContentType?.MediaType);
            return (WhatsAppMediaOutcome.Downloaded, new WhatsAppDownloadedMedia(buffer.ToArray(), contentType));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (WhatsAppMediaOutcome.Unavailable, null);
        }
    }

    // The address comes from Meta's answer: only Meta's own media hosts are fetched, with the bearer token, so the token never reaches another host.
    internal static bool IsMetaMediaAddress(string? address, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps || !parsed.IsDefaultPort
            || !string.IsNullOrEmpty(parsed.UserInfo) || parsed.HostNameType != UriHostNameType.Dns)
            return false;
        var host = parsed.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (!(host == "lookaside.fbsbx.com" || host.EndsWith(".fbsbx.com", StringComparison.Ordinal)
            || host.EndsWith(".whatsapp.net", StringComparison.Ordinal) || host.EndsWith(".fbcdn.net", StringComparison.Ordinal)))
            return false;
        uri = parsed;
        return true;
    }

    // Meta keeps the media of a message for a limited time: an unknown or expired id is gone for good; a token problem, a limit or an outage is worth another try.
    private static WhatsAppMediaOutcome Classify(HttpResponseMessage response) =>
        (int)response.StatusCode is 400 or 404 or 410 ? WhatsAppMediaOutcome.Gone : WhatsAppMediaOutcome.Unavailable;

    private static string? Word(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}
