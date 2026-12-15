using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Extensions;
using Casazen.Web.Platform.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Infrastructure;

/// <summary>
/// The limit of the guest's messages per session (DB-14a), next to the per-IP policy <see cref="RateLimitPolicies.GuestMessageSend"/>: a fixed
/// window (20 per hour by default) per guest of a booking, whatever the IP the guest writes from, so one guest cannot fill the inbox of
/// the host from many networks. The key is a hash of the org of the session, the booking code and the hash of the guest's email, never
/// one of them in the clear. Counters live in memory, per replica.
/// </summary>
/// <remarks>
/// Configuration (context <c>docs/documentazione-tecnica.md#13-inbox-crm-e-marketing</c>): <c>RateLimiting:GuestMessagePerSession:PermitLimit</c> and
/// <c>WindowSeconds</c>.
/// </remarks>
public sealed class GuestMessageSessionRateLimiter(IConfiguration configuration) : PerEmailRateLimiter(Policy, configuration)
{
    public static RateLimitPolicyDefinition Policy { get; } = new("GuestMessagePerSession", 20, TimeSpan.FromHours(1));
}

/// <summary>
/// Puts the sending of a message of the guest under <see cref="GuestMessageSessionRateLimiter"/>, for the guest of the session and the booking
/// code of the route: over the limit it answers 429 <c>rate_limited</c> with <c>Retry-After</c> (the contract of the per-IP policies) and
/// nothing is written.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GuestMessageSessionRateLimitAttribute() : TypeFilterAttribute(typeof(GuestMessageSessionRateLimitFilter));

public sealed class GuestMessageSessionRateLimitFilter(
    GuestMessageSessionRateLimiter limiter,
    ILogger<GuestMessageSessionRateLimitFilter> logger) : PartitionRateLimitFilter(limiter, logger)
{
    protected override (string? Scope, string Key)? Partition(ActionExecutingContext context)
    {
        var ticket = context.HttpContext.User.GetGuestSessionTicket();
        var code = context.RouteData.Values["code"]?.ToString();
        if (ticket is null || string.IsNullOrWhiteSpace(code))
            return null;

        var normalized = BookingCodes.TryNormalize(code, out var stored) ? stored : code.Trim().ToUpperInvariant();
        return ($"{ticket.OrgId:N}|{normalized}", ticket.EmailHash);
    }
}
