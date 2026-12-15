using System.Text.Json;
using Casazen.Core.Events;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Octorate;

public sealed partial class OctorateApiClient
{
    private const int MaxSubscriptionEndpointLength = 2048;

    public async Task<OctorateWebhookSubscription[]> GetWebhookSubscriptionsAsync(CancellationToken ct)
    {
        var answer = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Address("/rest/v1/subscription")), "subscription-list", ct);
        if (string.IsNullOrWhiteSpace(answer.Body))
            return [];

        using var document = ParseJson(answer);
        return Items(document.RootElement).Select(ReadSubscription).ToArray();
    }

    public async Task<OctorateWebhookSubscription> SubscribeWebhookAsync(string eventName, string endpoint, CancellationToken ct)
    {
        var name = OctorateWebhookEvents.Normalize(eventName)
            ?? throw new ArgumentException("A subscription is made for an Octorate event name.", nameof(eventName));
        if (string.IsNullOrWhiteSpace(endpoint)
            || endpoint.Length > MaxSubscriptionEndpointLength
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("Octorate notifies only an absolute https address.", nameof(endpoint));
        }

        var answer = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, Address($"/rest/v1/subscription/{name}"))
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("url", endpoint)]),
            },
            "subscription-create",
            ct);
        // A created subscription whose answer cannot be read is still created: the next check finds it in the list.
        if (string.IsNullOrWhiteSpace(answer.Body))
            return new OctorateWebhookSubscription(null, name, null, null);

        try
        {
            using var document = JsonDocument.Parse(answer.Body);
            return ReadSubscription(Unwrap(document.RootElement));
        }
        catch (JsonException)
        {
            return new OctorateWebhookSubscription(null, name, null, null);
        }
    }

    private static OctorateWebhookSubscription ReadSubscription(JsonElement item) => new(
        OctorateJson.Text(item, "id"),
        OctorateWebhookEvents.Normalize(OctorateJson.Text(item, "type", "event")),
        OctorateJson.Text(item, "endpoint", "url"),
        OctorateJson.Bool(item, "enabled"));
}
