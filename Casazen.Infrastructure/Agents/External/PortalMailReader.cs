using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Casazen.Core.Agents.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>Reads a message that arrived at an address of CasaZen. The call that announces it carries no text, only its identifier.</summary>
public interface IPortalMailReader
{
    Task<PortalMail?> ReadAsync(string messageId, CancellationToken ct);
}

/// <param name="IsAuthentic">The receiving server checked that the message comes from the domain it says.</param>
public sealed record PortalMail(IReadOnlyList<string> Recipients, string Sender, string Text, DateTime SentAt, bool IsAuthentic)
{
    public override string ToString() => nameof(PortalMail);
}

public sealed class ResendPortalMailReader(HttpClient http, IOptionsMonitor<PortalOptions> options, TimeProvider clock, ILogger<ResendPortalMailReader> logger) : IPortalMailReader
{
    private const string Endpoint = "https://api.resend.com/emails/receiving/";

    private const string Pass = "pass";

    private static readonly string[] Checks = ["dmarc", "dkim", "spf"];

    public async Task<PortalMail?> ReadAsync(string messageId, CancellationToken ct)
    {
        if (options.CurrentValue.Mailbox.ApiKey is not { Length: > 0 } key || !Guid.TryParse(messageId, out var id))
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Endpoint}{id:D}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        var root = document.RootElement;
        var isAuthentic = IsAuthentic(root);
        if (!isAuthentic)
            logger.LogWarning("Message {MessageId} for the codes of the portals did not prove where it comes from: it is ignored", id);
        return new PortalMail(
            [.. Texts(root, "to").Concat(Texts(root, "received_for")).Distinct(StringComparer.OrdinalIgnoreCase)],
            Text(root, "from") ?? string.Empty,
            string.Join('\n', new[] { Text(root, "subject"), Text(root, "text") ?? Text(root, "html") }.OfType<string>()),
            root.TryGetProperty("created_at", out var at) && at.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(at.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var sent)
                ? sent.UtcDateTime
                : clock.GetUtcNow().UtcDateTime,
            isAuthentic);
    }

    // Not every public body declares a DMARC rule; the ones that do must be obeyed.
    private static bool IsAuthentic(JsonElement root)
    {
        if (!root.TryGetProperty("authentication", out var known) || known.ValueKind != JsonValueKind.Object)
            return false;

        var results = Checks.ToDictionary(check => check, check => Result(known, check), StringComparer.Ordinal);
        return results["dmarc"] != "fail" && results.Values.Contains(Pass, StringComparer.Ordinal);
    }

    private static string? Result(JsonElement known, string check)
    {
        if (!known.TryGetProperty(check, out var value))
            return null;
        return (value.ValueKind == JsonValueKind.Object ? Text(value, "result") : value.ValueKind == JsonValueKind.String ? value.GetString() : null)?.ToLowerInvariant();
    }

    private static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<string> Texts(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            yield break;
        if (value.ValueKind == JsonValueKind.String)
            yield return value.GetString()!;
        if (value.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var item in value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String))
            yield return item.GetString()!;
    }
}
