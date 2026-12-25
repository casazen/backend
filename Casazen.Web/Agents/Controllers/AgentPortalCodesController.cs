using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.External;
using Casazen.Web.Infrastructure;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Agents.Controllers;

/// <summary>
/// The messages with the codes of the sites. The providers call it: who signs the call is known, who wrote the message is checked later against the card of the site. The answer
/// says nothing about what the message was for.
/// </summary>
[ApiController]
[Route("api/webhooks/agent-codes")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentBrowser)]
[AllowAnonymous]
public sealed class AgentPortalCodesController(IOptionsMonitor<PortalOptions> options, TimeProvider clock, IBackgroundJobClient jobs) : ControllerBase
{
    private const string Received = "email.received";

    [HttpPost("email")]
    [RequestSizeLimit(131_072)]
    public async Task<IActionResult> Email(CancellationToken ct)
    {
        if (options.CurrentValue.Mailbox is not { WebhookSecret: { Length: > 0 } secret, Domain.Length: > 0, ApiKey.Length: > 0 })
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var payload = await reader.ReadToEndAsync(ct);
        if (!ResendWebhookSignature.IsValid(
                secret, payload, Request.Headers["svix-id"].ToString(), Request.Headers["svix-timestamp"].ToString(), Request.Headers["svix-signature"].ToString(), clock.GetUtcNow().ToUnixTimeSeconds()))
        {
            return Unauthorized();
        }

        if (MessageOf(payload) is { } id)
            jobs.Enqueue<PortalAccessJob>(job => job.ReceiveMailAsync(id, CancellationToken.None));
        return NoContent();
    }

    [HttpPost("sms")]
    [RequestSizeLimit(16_384)]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> Sms([FromServices] IPortalSmsProvider provider, [FromServices] PortalSmsInbox inbox, CancellationToken ct)
    {
        if (!provider.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var form = (await Request.ReadFormAsync(ct)).ToDictionary(field => field.Key, field => field.Value.ToString(), StringComparer.Ordinal);
        if (provider.Read(form, Request.Headers[provider.SignatureHeader].ToString()) is not { } message)
            return Unauthorized();

        await inbox.ReceiveAsync(message, ct);
        return NoContent();
    }

    private static string? MessageOf(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == Received
                && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("email_id", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var known)
                ? known.ToString("D")
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
