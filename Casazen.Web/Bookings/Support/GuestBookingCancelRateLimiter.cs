using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Extensions;
using Casazen.Web.Platform.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Infrastructure;

/// <summary>
/// The limit of the guest's cancellations per booking (DB-08a), next to the per-IP policy <see cref="RateLimitPolicies.GuestBookingCancel"/>:
/// a fixed window (5 per 15 minutes by default) per booking, whatever the IP the guest cancels from, so a booking cannot be hammered from
/// many networks (a payment in progress makes each attempt a call to Stripe). Every attempt counts, whether it cancels or not. The key is
/// a hash of the org of the session and the booking code (guest area) or of the booking id (the host's link), never one of them in the
/// clear. Counters live in memory, per replica.
/// </summary>
/// <remarks>
/// Configuration (context <c>docs/documentazione-tecnica.md#4-booking-engine-e-siti-pubblici</c>): <c>RateLimiting:GuestBookingCancelPerBooking:PermitLimit</c> and
/// <c>WindowSeconds</c>.
/// </remarks>
public sealed class GuestBookingCancelRateLimiter(IConfiguration configuration) : PerEmailRateLimiter(Policy, configuration)
{
    public static RateLimitPolicyDefinition Policy { get; } = new("GuestBookingCancelPerBooking", 5, TimeSpan.FromMinutes(15));
}

/// <summary>
/// Puts the cancellation of a guest under <see cref="GuestBookingCancelRateLimiter"/>, for the booking of the route: the code of the
/// guest of the session (<c>{code}</c>) or the id of the booking of the host's link (<c>{id}</c>). Over the limit it answers 429
/// <c>rate_limited</c> with <c>Retry-After</c> (the contract of the per-IP policies) and nothing is cancelled.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GuestBookingCancelRateLimitAttribute() : TypeFilterAttribute(typeof(GuestBookingCancelRateLimitFilter));

public sealed class GuestBookingCancelRateLimitFilter(
    GuestBookingCancelRateLimiter limiter,
    ILogger<GuestBookingCancelRateLimitFilter> logger) : PartitionRateLimitFilter(limiter, logger)
{
    protected override (string? Scope, string Key)? Partition(ActionExecutingContext context)
    {
        if (context.RouteData.Values["code"]?.ToString() is { Length: > 0 } code
            && context.HttpContext.User.GetGuestSessionTicket() is { } ticket)
        {
            var key = BookingCodes.TryNormalize(code, out var stored) ? stored : code.Trim().ToUpperInvariant();
            return (ticket.OrgId.ToString("N"), key);
        }

        return context.RouteData.Values["id"]?.ToString() is { Length: > 0 } id
            ? ("link", id.Trim().ToLowerInvariant())
            : null;
    }
}
