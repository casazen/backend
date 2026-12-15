using Casazen.Core.Suppliers;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Extensions;
using Casazen.Web.Platform.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Infrastructure;

/// <summary>
/// Second limit of the booking from a supplier's showcase (SP-10): a fixed window per e-mail address <b>and supplier</b>, on top of
/// the per-IP policy <see cref="RateLimitPolicies.PublicSupplierBookingCreate"/>, so that one address cannot be used to hold
/// many slots of one supplier from many IPs, nor to fill a person's mailbox with its verification e-mails. Every attempt counts,
/// whether the booking succeeds or not, so the limit never tells whether the address is known.
/// </summary>
/// <remarks>
/// Configuration (context <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>): <c>RateLimiting:SupplierBookingCreatePerEmail:PermitLimit</c> and
/// <c>WindowSeconds</c> (default 3 per hour). The partition key is a hash of the supplier's slug and the normalized e-mail,
/// never the address. Counters live in memory, per replica; the durable cap (three bookings of one address waiting for the
/// check, counted in the database) is in the booking service.
/// </remarks>
public sealed class SupplierBookingEmailRateLimiter(IConfiguration configuration) : PerEmailRateLimiter(Policy, configuration)
{
    public static RateLimitPolicyDefinition Policy { get; } = new("SupplierBookingCreatePerEmail", 3, TimeSpan.FromHours(1));

    protected override string NormalizeEmail(string email) => ShowcaseBookingRules.NormalizeEmail(email);

    public override bool TryAcquire(string? supplierSlug, string email, out TimeSpan retryAfter)
    {
        ArgumentNullException.ThrowIfNull(supplierSlug);
        return base.TryAcquire(supplierSlug, email, out retryAfter);
    }
}

/// <summary>
/// Puts the booking action under <see cref="SupplierBookingEmailRateLimiter"/>, for the e-mail of its
/// <see cref="CreatePublicSupplierBookingRequest"/> (or, SP-10b, of the <see cref="CreatePublicSupplierInquiryRequest"/> of a request on
/// measure: the same address has one budget for both) and the supplier of the route: over the limit it answers 429
/// <c>rate_limited</c> with <c>Retry-After</c> (the contract of the per-IP policies) and the booking is not made. Runs after the
/// model validation.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SupplierBookingEmailRateLimitAttribute() : TypeFilterAttribute(typeof(SupplierBookingEmailRateLimitFilter));

public sealed class SupplierBookingEmailRateLimitFilter(
    SupplierBookingEmailRateLimiter limiter,
    ILogger<SupplierBookingEmailRateLimitFilter> logger) : PartitionRateLimitFilter(limiter, logger)
{
    protected override (string? Scope, string Key)? Partition(ActionExecutingContext context)
    {
        var email = context.ActionArguments.Values.OfType<CreatePublicSupplierBookingRequest>().FirstOrDefault()?.Email
                    ?? context.ActionArguments.Values.OfType<CreatePublicSupplierInquiryRequest>().FirstOrDefault()?.Email;
        var slug = context.RouteData.Values["slug"]?.ToString();
        return string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(slug) ? null : (slug, email);
    }
}
