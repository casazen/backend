using Casazen.Core.Services;
using Casazen.Web.DTOs;
using Casazen.Web.Extensions;
using Casazen.Web.Platform.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Infrastructure;

/// <summary>
/// Third limit of the guest session (DB-06a), next to the per-IP policy <see cref="RateLimitPolicies.PublicGuestSession"/> and the per-email limit
/// <see cref="GuestBookingEmailRateLimiter"/>: a fixed window per booking code, whatever the IP and the address, so trying the addresses of
/// one booking from many IPs is bounded too (the per-email limit bounds the opposite, trying the codes of one address). Every attempt counts,
/// found or not, so the limit never tells whether a booking exists.
/// </summary>
/// <remarks>
/// Configuration (context <c>docs/documentazione-tecnica.md#4-booking-engine-e-siti-pubblici</c>): <c>RateLimiting:GuestSessionPerCode:PermitLimit</c> and
/// <c>WindowSeconds</c> (default 10 per 15 minutes). The partition key is a hash of the code in its stored form, whatever the org
/// (a code is random, 50 bits), never the code itself. Counters live in memory, per replica.
/// </remarks>
public sealed class GuestSessionCodeRateLimiter(IConfiguration configuration) : PerEmailRateLimiter(Policy, configuration)
{
    public static RateLimitPolicyDefinition Policy { get; } = new("GuestSessionPerCode", 10, TimeSpan.FromMinutes(15));

    protected override string NormalizeEmail(string email) =>
        BookingCodes.TryNormalize(email, out var code) ? code : email.Trim().ToUpperInvariant();
}

/// <summary>
/// Puts the opening of a guest session under <see cref="GuestSessionCodeRateLimiter"/>, for the code of its body, read through
/// <see cref="IGuestBookingCodeRequest"/> (the session's <see cref="GuestSessionRequest"/>, whichever proof it carries, e-mail or the digits of
/// the phone): over the limit it answers 429 <c>rate_limited</c> with <c>Retry-After</c> (the contract of the per-IP policies) and the booking is not
/// read. Runs after the model validation.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GuestSessionCodeRateLimitAttribute() : TypeFilterAttribute(typeof(GuestSessionCodeRateLimitFilter));

public sealed class GuestSessionCodeRateLimitFilter(
    GuestSessionCodeRateLimiter limiter,
    ILogger<GuestSessionCodeRateLimitFilter> logger) : PartitionRateLimitFilter(limiter, logger)
{
    protected override (string? Scope, string Key)? Partition(ActionExecutingContext context)
    {
        var code = context.ActionArguments.Values.OfType<IGuestBookingCodeRequest>().FirstOrDefault()?.BookingCode;
        return string.IsNullOrWhiteSpace(code) ? null : (null, code);
    }
}
