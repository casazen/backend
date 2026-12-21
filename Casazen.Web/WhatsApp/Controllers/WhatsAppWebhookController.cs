using Casazen.Web.Infrastructure;
using Casazen.Core.Features;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Options;
using Casazen.Infrastructure.Jobs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Controllers;

[FeatureGate(FeatureFlags.WhatsAppHub)]
[ApiController]
[AllowAnonymous]
[Route("api/webhooks/whatsapp")]
public sealed class WhatsAppWebhookController(IOptions<WhatsAppHubOptions> settings, IWhatsAppWebhookQueue queue) : ControllerBase
{
    [HttpGet]
    public IActionResult Verify([FromQuery(Name = "hub.mode")] string? mode, [FromQuery(Name = "hub.verify_token")] string? token,
        [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        if (!settings.Value.Enabled) return NotFound();
        if (mode != "subscribe" || token is null || challenge is null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(settings.Value.VerifyToken)))
            return Unauthorized();
        return Content(challenge, "text/plain");
    }

    // Meta waits a few seconds and then sends again: the signed body is queued and the answer comes at once; the work runs in WhatsAppWebhookJob.
    [HttpPost]
    [RequestSizeLimit(3 * 1024 * 1024)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        if (!settings.Value.Enabled) return NotFound();
        var header = Request.Headers["X-Hub-Signature-256"].ToString();
        if (header.Length != 71 || !header.StartsWith("sha256=", StringComparison.Ordinal) || !header[7..].All(Uri.IsHexDigit))
            return Unauthorized();
        using var body = new MemoryStream();
        await Request.Body.CopyToAsync(body, ct);
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.Value.AppSecret), body.GetBuffer().AsSpan(0, (int)body.Length));
        if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(header[7..])))
            return Unauthorized();
        await queue.EnqueueAsync(body.ToArray(), ct);
        return Ok();
    }
}
