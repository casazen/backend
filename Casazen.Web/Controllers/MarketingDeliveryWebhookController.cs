using System.Text;
using System.Text.Json;
using Casazen.Infrastructure.External;
using Casazen.Web.BackgroundJobs;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/webhooks/marketing/resend")]
[AllowAnonymous]
public sealed class MarketingDeliveryWebhookController(IConfiguration config, TimeProvider clock, IBackgroundJobClient jobs) : ControllerBase
{
    public const string SecretKey = "Email:MarketingWebhookSecret";

    [HttpPost]
    [RequestSizeLimit(131072)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        var secret = config[SecretKey];
        if (string.IsNullOrWhiteSpace(secret)) return StatusCode(503);
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var payload = await reader.ReadToEndAsync(ct);
        if (!ResendWebhookSignature.IsValid(secret, payload, Request.Headers["svix-id"].ToString(), Request.Headers["svix-timestamp"].ToString(),
                Request.Headers["svix-signature"].ToString(), clock.GetUtcNow().ToUnixTimeSeconds())) return Unauthorized();
        JsonDocument document;
        try { document = JsonDocument.Parse(payload); }
        catch (JsonException) { return BadRequest(); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return BadRequest();
            if (!data.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object ||
                !tags.TryGetProperty("campaign_delivery", out var tag) || tag.ValueKind != JsonValueKind.String ||
                !Guid.TryParseExact(tag.GetString(), "N", out var id)) return NoContent();
            if (MarketingDeliveryEventJob.Classify(type.GetString(), data) is { } outcome)
                jobs.Enqueue<MarketingDeliveryEventJob>(job => job.RunAsync(id, outcome, CancellationToken.None));
            return NoContent();
        }
    }
}
