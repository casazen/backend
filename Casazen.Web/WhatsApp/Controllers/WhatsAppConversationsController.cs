using Casazen.Core.Features;
using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Messages;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.Controllers;

[FeatureGate(FeatureFlags.WhatsAppHub)]
[ApiController]
[PrivateAnswer]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[Route("api/messages/whatsapp")]
public sealed class WhatsAppConversationsController(IOrgContextResolver orgs, IHostScopeResolver scopes,
    WhatsAppNumberDirectory numbers, WhatsAppChatService chat, WhatsAppMediaService media) : ControllerBase
{
    public sealed record Sender(string Id, string DisplayNumber, string OpeningText);
    public sealed record StartRequest(string NumberId, string Recipient);

    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [HttpGet("senders")]
    public async Task<ActionResult<IReadOnlyList<Sender>>> Senders(CancellationToken ct)
    {
        var scope = await ScopeAsync(ct);
        if (scope is null) return Forbid();
        if (scope.GrantedToUserId != null) return Ok(Array.Empty<Sender>());
        var senders = await numbers.SendersAsync(scope.OrgId, ct);
        return Ok(senders.Select(n => new Sender(n.Id, n.DisplayNumber, n.OpeningText)).ToList());
    }

    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [HttpPost("conversations")]
    [EnableRateLimiting(RateLimitPolicies.HostMessageSend)]
    [RequestSizeLimit(4096)]
    public async Task<ActionResult<MessageReplyDto>> Start(StartRequest request, [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
    {
        var scope = await ScopeAsync(ct);
        if (scope is null) return Forbid();
        var result = await chat.StartAsync(scope, request.NumberId, request.Recipient, key, ct);
        return Ok(MessageReplyDto.From(result));
    }

    [HttpGet("conversations/{threadId:guid}/history")]
    public async Task<ActionResult<IReadOnlyList<MessageHubMessageDto>>> History(Guid threadId, [FromQuery] Guid before, CancellationToken ct)
    {
        var scope = await ScopeAsync(ct);
        if (scope is null) return Forbid();
        var messages = await chat.EarlierAsync(scope, threadId, before, ct);
        return Ok(messages.Select(MessageHubMessageDto.From));
    }

    // Pictures, videos and sounds are shown in the chat; any other file is only downloaded. Nothing is cached and nothing is sniffed.
    [HttpGet("conversations/{threadId:guid}/messages/{messageId:guid}/media")]
    public async Task<IActionResult> Media(Guid threadId, Guid messageId, CancellationToken ct)
    {
        var scope = await ScopeAsync(ct);
        if (scope is null) return Forbid();
        var file = await media.OpenAsync(scope, threadId, messageId, ct);
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        return file.Inline
            ? File(file.Content, file.ContentType)
            : File(file.Content, file.ContentType, file.FileName);
    }

    private async Task<HostScope?> ScopeAsync(CancellationToken ct) =>
        await orgs.GetOrProvisionOrgIdAsync(ct) is { } orgId ? await scopes.ResolveHostScopeAsync(User, orgId, ct) : null;
}
