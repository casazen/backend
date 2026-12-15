using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Services;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Controllers;

/// <summary>
/// Public showcase of an active supplier, behind <c>/fornitori/{slug}</c> of the web app (SU-13, A4-16), and, since SP-09, its
/// published services, free slots and price estimate. Anonymous, rate limited, JSON never indexed (the showcase page is), no cookie, and nothing about a
/// person or about the supplier's private calendar: only what the supplier published. Runbook
/// <c>docs/runbooks/suppliers.md</c> sections 18 and 22.
/// </summary>
/// <remarks>
/// <para><b>One 404.</b> An unknown slug and a supplier that is not active (pending or suspended) answer the same on every
/// endpoint; an unknown, draft, paused or deleted service, and a service of another supplier, answer the same too.</para>
/// <para><b>Paused (SP-13a).</b> A showcase the supplier paused answers its slots and its estimate with 422 <c>supplier_booking_offline</c>, as the
/// booking does; the page itself keeps answering, with <c>paused: true</c> when the supplier published content.</para>
/// <para><b>The flag.</b> The four endpoints added by SP-09 are behind <c>Features:SupplierShowcaseBooking</c> (off by
/// default): with it off they answer 404 like a route that does not exist. The page itself
/// (<c>GET api/public/suppliers/{slug}</c>) keeps answering, and with the flag off it reads exactly as it did before SP-09.</para>
/// </remarks>
[ApiController]
[Route("api/public/suppliers")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.PublicRead)]
public class PublicSupplierController(
    IPublicSupplierShowcaseService showcase,
    IComuneDirectory comuneDirectory,
    ISupplierService supplierService,
    IFeatureFlags featureFlags,
    SupplierSiteService sites,
    IOptions<ShowcaseBookingOptions> bookingOptions,
    ISupplierFundsService? funds = null) : ControllerBase
{
    /// <summary>
    /// The showcase of the active supplier with this slug (looked up lowercase). 404 <c>not_found</c> for an unknown slug and
    /// for a supplier that is not active (pending or suspended): the page says "does not exist" for both. The answer carries
    /// <c>X-Robots-Tag: noindex</c>: this JSON answer is never a page to index; the page is <c>/fornitori/{slug}</c> (crawler HTML from <c>GET api/public/seo/suppliers/{slug}</c>). With the flag
    /// <c>SupplierShowcaseBooking</c> on it also carries <c>services</c> (the published ones, with price and unit) and, once
    /// measured, <c>medianResponseMinutes</c>; with it off those two are left out and the answer is the one of SU-13.
    /// </summary>
    [HttpGet("{slug}")]
    [ProducesResponseType(typeof(SupplierShowcaseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public Task<ActionResult<SupplierShowcaseDto>> GetBySlug(string slug, CancellationToken ct) =>
        PageAsync(slug, standalone: false, ct);

    [HttpGet("{slug}/site")]
    public Task<ActionResult<SupplierShowcaseDto>> GetSite(string slug, CancellationToken ct) =>
        PageAsync(slug, standalone: true, ct);

    [HttpGet("{slug}/widget")]
    [FeatureGate(FeatureFlags.SupplierShowcaseBooking)]
    public async Task<IActionResult> Widget(string slug, [FromQuery] string? origin, CancellationToken ct)
    {
        MarkNotIndexable();
        Response.Headers.CacheControl = "no-store";
        var profile = await showcase.FindActiveSupplierAsync(slug, ct);
        if (profile is null || await sites.GetAsync(profile.OrgId, ct) is not { Smart: true } site ||
            !new SupplierSite(site.Enabled, site.Domains).Allows(origin))
            return SupplierNotFound();
        return Ok(new { allowed = true });
    }

    private async Task<ActionResult<SupplierShowcaseDto>> PageAsync(string slug, bool standalone, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        MarkNotIndexable();

        var profile = await showcase.FindActiveSupplierAsync(slug, ct);
        if (profile is null)
            return SupplierNotFound();

        var site = await sites.GetAsync(profile.OrgId, ct);
        if (standalone && site?.Enabled != true)
            return SupplierNotFound();

        var listed = await comuneDirectory.GetByIstatCodesAsync(SupplierComuniView.LookupCodes(profile), ct);
        var today = TimeProvider.System.TodayInRomeAsDateOnly();
        var availability = await supplierService.GetAvailabilityAsync(profile.OrgId, today, today.AddDays(13), ct);

        var dto = SupplierShowcaseMapper.ToDto(profile, listed, availability);

        if (site?.Enabled == true || featureFlags.IsEnabled(FeatureFlags.SupplierShowcaseBooking))
            dto.SiteEnabled = site?.Enabled == true;

        var page = await showcase.GetPublishedPageAsync(profile, ct);
        if (page is not null)
            PublicShowcaseMapper.Apply(dto, page);

        if (featureFlags.IsEnabled(FeatureFlags.SupplierShowcaseBooking))
        {
            dto.BookingEnabled = site?.Smart == true;
            // The profile can accept an inquiry even before the supplier publishes a custom site.
            dto.PrivacyNoticeVersion ??= bookingOptions.Value.CurrentPrivacyNoticeVersion;
            var extension = await showcase.GetExtensionAsync(profile, ct);
            var nextSlots = page is { BookingsOpen: true }
                ? await showcase.GetNextSlotsAsync(profile, extension.Services, ct)
                : new Dictionary<string, DateTime>();
            dto.Services = extension.Services
                .Select(service =>
                {
                    var card = PublicSupplierMapper.ToSummaryDto(service);
                    card.Currency = StayCurrency.Normalize(profile.Currency);
                    if (nextSlots.TryGetValue(service.Slug, out var next))
                        card.NextSlotUtc = next;
                    return card;
                })
                .ToList();
            dto.MedianResponseMinutes = extension.MedianResponseMinutes;
        }

        return Ok(dto);
    }

    /// <summary>
    /// The published (<c>Active</c>) services of the supplier, by the supplier's order, each in full as the detail is: name,
    /// category, summary, description, "from" price and unit, whether the prices include VAT as the supplier declared, duration,
    /// what is included and excluded, photos and the structured supplements the estimate is computed from. 404 <c>not_found</c>
    /// as the page; 404 (no body worth reading) while the flag is off.
    /// </summary>
    [HttpGet("{slug}/services")]
    [FeatureGate(FeatureFlags.SupplierShowcaseBooking)]
    [ProducesResponseType(typeof(PublicSupplierServiceListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PublicSupplierServiceListResponse>> ListServices(string slug, CancellationToken ct)
    {
        MarkNotIndexable();

        var supplier = await showcase.FindActiveSupplierAsync(slug, ct);
        if (supplier is null)
            return SupplierNotFound();

        var services = await showcase.ListServicesAsync(supplier, ct);
        return Ok(new PublicSupplierServiceListResponse
        {
            Items = services.Select(service => WithCurrency(PublicSupplierMapper.ToDetailDto(service), supplier)).ToList(),
            Total = services.Count,
        });
    }

    [HttpGet("{slug}/services/{serviceSlug}")]
    [FeatureGate(FeatureFlags.SupplierShowcaseBooking)]
    [ProducesResponseType(typeof(PublicSupplierServiceDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PublicSupplierServiceDetailDto>> GetService(string slug, string serviceSlug, CancellationToken ct)
    {
        MarkNotIndexable();

        var supplier = await showcase.FindActiveSupplierAsync(slug, ct);
        if (supplier is null)
            return SupplierNotFound();

        var service = await showcase.FindServiceAsync(supplier, serviceSlug, ct);
        return service is null ? ServiceNotFound() : Ok(WithCurrency(PublicSupplierMapper.ToDetailDto(service), supplier));
    }

    /// <summary>
    /// The free slots of a service: <c>?service=</c> (its slug, required), <c>from</c> (a date, Europe/Rome; default and never
    /// before today) and <c>days</c> (1 to 62, default 14), cut at the supplier's horizon. Each day says whether it is
    /// available and lists its slots in UTC and in Rome time; a day without a slot is just "not available", with no reason.
    /// Computed by the supplier's slot planner and cached for 30 seconds: <b>a slot shown is not a promise</b>, the booking
    /// recomputes it. With <c>urgent=true</c> (SP-04c) the urgent slots instead (<c>urgent: true</c> in the answer and in each slot):
    /// today and tomorrow only, in the supplier's urgent window (outside its working hours too), from 30 minutes from now,
    /// <c>bookableUntil</c> tomorrow, and no day at all for a service or a supplier that does not accept urgent requests (see
    /// <c>urgent</c> of the service); holidays, closed days, blocks, other requests, the pause and the daily maximum still apply. A
    /// client that does not send <c>urgent</c> gets what it always got. 400 <c>validation_error</c> for a missing service or a
    /// <c>days</c> outside 1 to 62.
    /// </summary>
    [HttpGet("{slug}/slots")]
    [FeatureGate(FeatureFlags.SupplierShowcaseBooking)]
    [EnableRateLimiting(RateLimitPolicies.PublicSupplierSlots)]
    [ProducesResponseType(typeof(PublicSlotsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PublicSlotsResponse>> GetSlots(
        string slug,
        [FromQuery] string? service,
        [FromQuery] DateOnly? from,
        [FromQuery] int? days,
        [FromQuery] bool? urgent,
        CancellationToken ct)
    {
        MarkNotIndexable();

        if (string.IsNullOrWhiteSpace(service))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SupplierSlotsServiceRequired");
        if (days is < 1 or > PublicShowcaseLimits.SlotsMaxDays)
            return this.ApiProblem(
                StatusCodes.Status400BadRequest,
                ProblemCodes.ValidationError,
                "SupplierSlotsDaysInvalid",
                PublicShowcaseLimits.SlotsMaxDays);

        var supplier = await showcase.FindActiveSupplierAsync(slug, ct);
        if (supplier is null)
            return SupplierNotFound();

        if (await showcase.IsPausedAsync(supplier, ct))
            throw ShowcaseBookingErrors.OfflineSupplier();

        var slots = await showcase.GetSlotsAsync(supplier, service, from, days, urgent ?? false, ct);
        return slots is null ? ServiceNotFound() : Ok(PublicSupplierMapper.ToDto(slots));
    }

    /// <summary>
    /// The price estimate of a service for the options, the quantity, the surface and the comune the customer chose: a total
    /// and its lines, <c>isEstimate</c>, and <c>requiresQuote</c> when there is no total: a service on quote, or a comune
    /// outside the supplier's zones (the supplier decides): both are a 200 answer that says "ask for a quote", never an error.
    /// VAT is only the supplier's declaration (<c>pricesIncludeVat</c>). 422 <c>supplier_quote_invalid</c> (with
    /// <c>fields</c>) for a value that does not fit the service.
    /// </summary>
    [HttpPost("{slug}/quote")]
    [FeatureGate(FeatureFlags.SupplierShowcaseBooking)]
    [EnableRateLimiting(RateLimitPolicies.PublicSupplierQuote)]
    [RequestSizeLimit(PublicShowcaseLimits.QuoteMaxBodyBytes)]
    [ProducesResponseType(typeof(PublicQuoteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PublicQuoteResponse>> Quote(string slug, [FromBody] PublicQuoteRequest request, CancellationToken ct)
    {
        MarkNotIndexable();

        var supplier = await showcase.FindActiveSupplierAsync(slug, ct);
        if (supplier is null)
            return SupplierNotFound();

        if (await showcase.IsPausedAsync(supplier, ct))
            throw ShowcaseBookingErrors.OfflineSupplier();

        try
        {
            var quote = await showcase.QuoteAsync(supplier, request.Service, PublicSupplierMapper.ToInput(request), ct);
            if (quote is null)
                return ServiceNotFound();

            var dto = PublicSupplierMapper.ToDto(quote);
            if (funds is not null && quote.Quote is { IsEstimate: true, TotalCents: { } price }
                && await funds.CanAuthorizeAsync(supplier.OrgId, price, ct))
            {
                dto.GuaranteeCents = 0;
            }

            return Ok(dto);
        }
        catch (SupplierQuoteRuleException ex)
        {
            var problem = ApiProblemDetails.Create(
                HttpContext, StatusCodes.Status422UnprocessableEntity, ex.Code, ex.MessageKey, ex.MessageArgs);
            problem.Extensions["fields"] = ex.Fields;
            return new ObjectResult(problem)
            {
                StatusCode = StatusCodes.Status422UnprocessableEntity,
                ContentTypes = { ApiProblemDetails.ContentType },
            };
        }
    }

    private void MarkNotIndexable() => Response.Headers["X-Robots-Tag"] = "noindex";

    private ObjectResult SupplierNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierShowcaseNotFound");

    private ObjectResult ServiceNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, SupplierServiceCatalogErrors.NotFound, "SupplierServiceNotFound");

    private static PublicSupplierServiceDetailDto WithCurrency(PublicSupplierServiceDetailDto dto, SupplierProfile supplier)
    {
        dto.Currency = StayCurrency.Normalize(supplier.Currency);
        return dto;
    }
}
