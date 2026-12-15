using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External;

public sealed record WhatsAppVerifiedNumber(string DisplayNumber, string OpeningText);

public sealed class WhatsAppManagementClient(HttpClient http, IOptions<WhatsAppHubOptions> options)
{
    // Only known Graph edges are requested. Paging cursors are treated as opaque data, never as URLs.
    private async Task<JsonElement> RequestAsync(string path, string bearer, CancellationToken ct, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, $"{options.Value.ApiVersion}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode >= 500 || (int)response.StatusCode == 429)
                    throw Failure("unavailable");
                throw Failure("access");
            }
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw Failure("unavailable");
            return json.RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw Failure("unavailable");
        }
    }

    private static string? Word(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private async Task<JsonElement?> FindAsync(string path, string token, Func<JsonElement, bool> matches, CancellationToken ct)
    {
        var next = path;
        var seen = new HashSet<string>();
        while (true)
        {
            var result = await RequestAsync(next, token, ct);
            if (!result.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array) throw Failure("unavailable");
            foreach (var row in rows.EnumerateArray())
                if (matches(row)) return row;
            if (!result.TryGetProperty("paging", out var paging) || Word(paging, "next") is null) return null;
            if (!paging.TryGetProperty("cursors", out var cursors) || Word(cursors, "after") is not { Length: > 0 } cursor || !seen.Add(cursor))
                throw Failure("unavailable");
            next = path + "&after=" + Uri.EscapeDataString(cursor);
        }
    }

    public async Task<WhatsAppVerifiedNumber> CheckAsync(string waba, string numberId, string token, string template, string language, bool subscribe, CancellationToken ct)
    {
        var app = options.Value;
        var debug = await RequestAsync("debug_token?input_token=" + Uri.EscapeDataString(token), $"{app.AppId}|{app.AppSecret}", ct);
        if (!debug.TryGetProperty("data", out var grant) || Word(grant, "app_id") != app.AppId ||
            !grant.TryGetProperty("is_valid", out var valid) || valid.ValueKind != JsonValueKind.True ||
            !grant.TryGetProperty("scopes", out var scopes) || scopes.ValueKind != JsonValueKind.Array)
            throw Failure("access");
        var permissions = scopes.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToHashSet();
        if (!permissions.Contains("whatsapp_business_management") || !permissions.Contains("whatsapp_business_messaging"))
            throw Failure("permissions");

        var proof = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(app.AppSecret), Encoding.UTF8.GetBytes(token)));
        var query = "?appsecret_proof=" + proof;
        var number = await FindAsync(waba + "/phone_numbers" + query + "&fields=id,display_phone_number,code_verification_status", token,
            n => Word(n, "id") == numberId, ct);
        if (number is null || Word(number.Value, "display_phone_number") is not { Length: > 0 } display ||
            Word(number.Value, "code_verification_status") != "VERIFIED") throw Failure("number");

        var model = await FindAsync(waba + "/message_templates" + query + "&fields=name,language,status,components&name=" + Uri.EscapeDataString(template),
            token, row => Word(row, "name") == template && Word(row, "language") == language && Word(row, "status") == "APPROVED", ct);
        if (model is null || !model.Value.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Array ||
            components.GetArrayLength() != 1 || Word(components[0], "type") != "BODY" || Word(components[0], "text") is not { Length: > 0 } body ||
            body.Contains("{{", StringComparison.Ordinal)) throw Failure("template");

        var subscribed = await FindAsync(waba + "/subscribed_apps" + query, token,
            row => row.TryGetProperty("whatsapp_business_api_data", out var info) && Word(info, "id") == app.AppId, ct);
        if (subscribed is null)
        {
            if (!subscribe) throw Failure("subscription");
            var result = await RequestAsync(waba + "/subscribed_apps" + query, token, ct, HttpMethod.Post);
            if (!result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
                throw Failure("subscription");
        }
        return new(display, body);
    }

    internal static DomainRuleException Failure(string code) => new("whatsapp_setup_" + code, "WhatsAppSetupFailed");
}
