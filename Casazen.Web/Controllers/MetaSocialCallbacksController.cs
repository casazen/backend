using System.Security.Cryptography;
using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External.Meta;
using Casazen.Infrastructure.Jobs;
using Casazen.Web.Infrastructure;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Controllers;

// Meta's server-to-server callbacks. Not behind the publishing flag (Meta may call them while it is off), only behind a configured Meta app; each
// answers at once and leaves the work to Hangfire.
[ApiController]
[Route("api/public/meta")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.PublicMetaCallback)]
[RequestSizeLimit(16 * 1024)]
public sealed class MetaSocialCallbacksController(IOptions<MetaSocialOptions> options, AppDbContext db, IBackgroundJobClient jobs,
    IConfiguration configuration, TimeProvider clock, ILogger<MetaSocialCallbacksController> logger) : ControllerBase
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    [HttpPost("deauthorize")]
    [Consumes("application/x-www-form-urlencoded", "multipart/form-data")]
    public IActionResult Deauthorize([FromForm(Name = "signed_request")] string? signedRequest)
    {
        if (!options.Value.IsConfigured) return NotFound();
        if (UserOf(signedRequest) is not { } user) return BadRequest();
        jobs.Enqueue<MetaUserDataDeletionJob>(j => j.DeauthorizeAsync(user, CancellationToken.None));
        logger.LogInformation("Meta deauthorize callback received and queued");
        return Ok();
    }

    [HttpPost("data-deletion")]
    [Consumes("application/x-www-form-urlencoded", "multipart/form-data")]
    public async Task<IActionResult> DataDeletion([FromForm(Name = "signed_request")] string? signedRequest, CancellationToken ct)
    {
        if (!options.Value.IsConfigured) return NotFound();
        if (UserOf(signedRequest) is not { } user) return BadRequest();
        var request = new MetaDataDeletionRequest
        {
            ConfirmationCode = RandomNumberGenerator.GetString(CodeAlphabet, 16),
            RequestedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.MetaDataDeletionRequests.Add(request);
        await db.SaveChangesAsync(ct);
        jobs.Enqueue<MetaUserDataDeletionJob>(j => j.DeleteAsync(request.Id, user, CancellationToken.None));
        var site = PublicSiteOptions.ResolveBaseUrl(configuration)?.TrimEnd('/') ?? "";
        logger.LogInformation("Meta data deletion request {RequestId} received and queued", request.Id);
        return Ok(new Dictionary<string, string>
        {
            ["url"] = $"{site}/legale/dati-meta?code={request.ConfirmationCode}",
            ["confirmation_code"] = request.ConfirmationCode,
        });
    }

    [HttpGet("data-deletion/{code}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DataDeletionStatus(string code, CancellationToken ct)
    {
        if (!options.Value.IsConfigured) return NotFound();
        if (code is not { Length: 16 } || !code.All(CodeAlphabet.Contains)) return NotFound();
        var request = await db.MetaDataDeletionRequests.AsNoTracking().SingleOrDefaultAsync(r => r.ConfirmationCode == code, ct);
        return request is null
            ? NotFound()
            : Ok(new { status = request.CompletedAt is null ? "received" : "completed", requestedAt = request.RequestedAt, completedAt = request.CompletedAt });
    }

    private string? UserOf(string? signedRequest)
    {
        var user = MetaSignedRequest.UserIdOf(signedRequest, options.Value.AppSecret, clock.GetUtcNow().UtcDateTime);
        if (user is null) logger.LogWarning("Meta callback refused: the signed request is missing or not signed by the app");
        return user;
    }
}
