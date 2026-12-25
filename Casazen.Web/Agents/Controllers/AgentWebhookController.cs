using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Http;
using Casazen.Web.Agents.Support;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.Agents.Controllers;

/// <summary>
/// Another program starts a flow. The call is authenticated by the signature of its body with the key of the flow («Standard Webhooks» headers); the work is done later, by the queue.
/// </summary>
[ApiController]
[Route(AgentWebhookKeys.Route + "/{" + TriggerKey + "}")]
[AllowAnonymous]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentWebhooks)]
public sealed class AgentWebhookController(IAgentWebhookInbox inbox) : ControllerBase
{
    public const string TriggerKey = "triggerKey";
    public const int MaxBodyBytes = 64 * 1024;

    /// <response code="202">Taken in charge. The same call sent again answers the same and starts nothing.</response>
    /// <response code="401">The address, the key, the signature or the hour is not right: the answer is one for all.</response>
    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.AgentWebhook)]
    [AgentWebhookIpRateLimit]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(string triggerKey, CancellationToken ct)
    {
        if (await BodyAsync(ct) is not { } body)
            return this.ApiProblem(StatusCodes.Status413PayloadTooLarge, "agent_webhook_too_large", "AgentWebhookTooLarge");

        var call = new AgentWebhookCall(
            Request.Headers[WebhookSignature.IdHeader], Request.Headers[WebhookSignature.TimestampHeader], Request.Headers[WebhookSignature.SignatureHeader], body);
        return await inbox.ReceiveAsync(triggerKey, call, ct) switch
        {
            AgentWebhookReceipt.Accepted => Accepted(),
            AgentWebhookReceipt.NotAnObject => this.ApiProblem(StatusCodes.Status400BadRequest, "agent_webhook_body_invalid", "AgentWebhookBodyInvalid"),
            AgentWebhookReceipt.TryAgain => this.ApiProblem(StatusCodes.Status503ServiceUnavailable, "agent_webhook_try_again", "AgentWebhookTryAgain"),
            _ => this.ApiProblem(StatusCodes.Status401Unauthorized, "agent_webhook_signature_invalid", "AgentWebhookSignatureInvalid"),
        };
    }

    private async Task<byte[]?> BodyAsync(CancellationToken ct)
    {
        if (Request.ContentLength > MaxBodyBytes)
            return null;

        var buffer = new byte[MaxBodyBytes + 1];
        var length = await Request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return length > MaxBodyBytes ? null : buffer[..length];
    }
}
