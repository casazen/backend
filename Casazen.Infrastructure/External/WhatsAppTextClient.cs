using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External;

public sealed record WhatsAppReceipt(OtaMessageDeliveryState State, string? ProviderId = null);

public sealed class WhatsAppTextClient(HttpClient http, IOptions<WhatsAppHubOptions> options)
{
    public async Task<WhatsAppReceipt> SendAsync(string numberId, WhatsAppHubNumber number, string recipient,
        Guid messageId, string body, bool template, CancellationToken ct)
    {
        var proof = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.Value.AppSecret), Encoding.UTF8.GetBytes(number.AccessToken)));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.Value.ApiVersion}/{numberId}/messages?appsecret_proof={proof}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", number.AccessToken);
        request.Content = template ? JsonContent.Create(new
        {
            messaging_product = "whatsapp",
            to = recipient,
            type = "template",
            template = new { name = number.OpeningTemplate, language = new { code = number.LanguageCode } },
            biz_opaque_callback_data = $"cz:{messageId:D}",
        }) : JsonContent.Create(new
        {
            messaging_product = "whatsapp",
            to = recipient,
            type = "text",
            text = new { body },
            biz_opaque_callback_data = $"cz:{messageId:D}",
        });
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return new((int)response.StatusCode is >= 400 and < 500 ? OtaMessageDeliveryState.Error : OtaMessageDeliveryState.ManualVerify);

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var providerId = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("messages", out var messages)
                && messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() > 0 && messages[0].ValueKind == JsonValueKind.Object
                && messages[0].TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            return string.IsNullOrWhiteSpace(providerId) ? new(OtaMessageDeliveryState.ManualVerify) : new(OtaMessageDeliveryState.Sent, providerId);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or TaskCanceledException)
        {
            return new(OtaMessageDeliveryState.ManualVerify);
        }
    }
}
