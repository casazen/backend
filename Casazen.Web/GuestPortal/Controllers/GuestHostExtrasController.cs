using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Authorize(Policy = CasazenPolicies.GuestPortalManage)]
[FeatureGate(FeatureFlags.GuestPortal)]
[PrivateAnswer]
public sealed class GuestHostExtrasController(
    AppDbContext db, IHostResourceLookup resources, IAuthorizationService authorization, GuestHostExtraService extras,
    GuestHostExtraTranslator translator) : ControllerBase
{
    [HttpGet("api/properties/{propertyId:guid}/guest-host-extras")]
    public async Task<IActionResult> Get(Guid propertyId, CancellationToken ct)
    {
        var scope = await resources.ForPropertyAsync(propertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();
        var records = await db.GuestHostExtras.AsNoTracking().Where(x => x.OrgId == scope.OrgId)
            .OrderBy(x => x.Name).ToListAsync(ct);
        return Ok(records.Select(x => new
        {
            x.Id,
            x.Name,
            x.Description,
            x.Price,
            x.Pricing,
            x.Inventory,
            x.CutoffHours,
            x.DuringStay,
            x.RequiresApproval,
            x.Calendar,
            DefaultTime = x.DefaultTime?.ToString("HH:mm", CultureInfo.InvariantCulture),
            HasTranslations = x.TranslationsJson != null,
            Published = x.PropertyIds.Contains(propertyId)
        }));
    }

    [HttpPut("api/properties/{propertyId:guid}/guest-host-extras/{id:guid}")]
    [RequestSizeLimit(16_384)]
    public async Task<IActionResult> Save(Guid propertyId, Guid id, ExtraInput input, CancellationToken ct)
    {
        var scope = await resources.ForPropertyAsync(propertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();

        if (string.IsNullOrWhiteSpace(input.Name) || input.Price != decimal.Round(input.Price, 2) ||
            !Enum.IsDefined(input.Pricing) || !Enum.IsDefined(input.Calendar) ||
            (input.Calendar == GuestHostExtraCalendar.EarlyCheckIn && input.DuringStay))
            return BadRequest();
        TimeOnly? defaultTime = null;
        if (!string.IsNullOrEmpty(input.DefaultTime))
        {
            if (!TimeOnly.TryParseExact(input.DefaultTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return BadRequest();
            defaultTime = parsed;
        }
        if (!GuestExtraDefaultTime.IsValid(input.Calendar, defaultTime))
            return BadRequest();

        var (savedId, forbidden) = await extras.SaveAsync(scope.OrgId, propertyId, id, new GuestHostExtra
        {
            Name = input.Name.Trim(),
            Description = input.Description?.Trim() ?? "",
            Price = input.Price,
            Pricing = input.Pricing,
            Inventory = input.Inventory,
            CutoffHours = input.CutoffHours,
            DuringStay = input.DuringStay,
            RequiresApproval = input.RequiresApproval,
            Calendar = input.Calendar,
            DefaultTime = defaultTime,
        }, input.Published, async otherId =>
        {
            var other = await resources.ForPropertyAsync(otherId, ct);
            return other is not null && await authorization.IsAuthorizedAsync(User, other, PropertyOperations.Write);
        }, ct);
        return forbidden ? Forbid() : savedId is { } itemId ? Ok(itemId) : NotFound();
    }

    [HttpPost("api/properties/{propertyId:guid}/guest-host-extras/{id:guid}/translate")]
    public async Task<IActionResult> Translate(Guid propertyId, Guid id, CancellationToken ct)
    {
        var scope = await resources.ForPropertyAsync(propertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();
        var query = db.GuestHostExtras.Where(x => x.OrgId == scope.OrgId && x.Id == id);
        var extra = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (extra is null) return NotFound();
        foreach (var otherId in extra.PropertyIds.Where(x => x != propertyId))
        {
            var other = await resources.ForPropertyAsync(otherId, ct);
            if (other is null || !await authorization.IsAuthorizedAsync(User, other, PropertyOperations.Write))
                return Forbid();
        }
        var translations = await translator.TranslateAsync(extra.OrgId, extra.Name, extra.Description, ct);
        if (translations is null) return UnprocessableEntity();
        var count = await query.Where(x => x.Name == extra.Name && x.Description == extra.Description && x.PropertyIds == extra.PropertyIds)
            .ExecuteUpdateAsync(x => x.SetProperty(e => e.TranslationsJson, translations), ct);
        return count == 1 ? NoContent() : Conflict();
    }

    [HttpGet("api/bookings/{bookingId:guid}/guest-host-extras")]
    public async Task<IActionResult> Orders(Guid bookingId, CancellationToken ct)
    {
        var scope = await resources.ForBookingAsync(bookingId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, BookingOperations.Write))
            return NotFound();

        var orders = await db.GuestHostExtraOrders.AsNoTracking().Where(x => x.OrgId == scope.OrgId && x.BookingId == bookingId)
            .OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
        return Ok(orders.Select(extras.View));
    }

    [HttpPut("api/bookings/{bookingId:guid}/guest-host-extras/{id:guid}")]
    public async Task<IActionResult> ChangeStatus(Guid bookingId, Guid id, OrderStatusInput input, CancellationToken ct)
    {
        var scope = await resources.ForBookingAsync(bookingId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, BookingOperations.Write))
            return NotFound();
        return await extras.ChangeStatusAsync(scope.OrgId, bookingId, id, input.Status, true, ct, input.AgreedTime) ? NoContent() : NotFound();
    }

    public sealed record OrderStatusInput(GuestHostExtraStatus Status, string? AgreedTime = null);
    public sealed record ExtraInput(
        [Required, MaxLength(120)] string Name,
        [MaxLength(2000)] string? Description,
        [Range(typeof(decimal), "0.50", "10000.00", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)] decimal Price,
        GuestHostExtraPricing Pricing,
        [Range(1, 10000)] int? Inventory,
        [Range(0, 720)] int CutoffHours,
        bool DuringStay, bool RequiresApproval, GuestHostExtraCalendar Calendar, bool Published,
        [RegularExpression("^([01][0-9]|2[0-3]):[0-5][0-9]$")] string? DefaultTime = null);
}

public sealed class PublicGuestHostExtrasController(GuestHostExtraService extras) : GuestPortalControllerBase
{
    [HttpGet("host-extras")]
    public async Task<IActionResult> Get([FromQuery] string? lang, CancellationToken ct)
    {
        var (offers, orders) = await extras.ListAsync(Portal, ct, lang);
        return Ok(new { offers, orders });
    }

    [HttpPost("host-extras/{extraId:guid}/orders")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> Order(Guid extraId, OrderInput input, CancellationToken ct) =>
        Ok(await extras.OrderAsync(Portal, extraId, input.Quantity, input.RequestId, ct, input.Note));

    [HttpPost("host-extra-orders/{id:guid}/payment")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> Pay(Guid id, CancellationToken ct) => Ok(await extras.PayAsync(Portal, id, ct));

    [HttpPost("host-extra-orders/payment")]
    [FeatureGate(FeatureFlags.GuestExtrasCart)]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> PayCart(CartInput input, CancellationToken ct) => Ok(await extras.PayCartAsync(Portal, input.OrderIds, ct));

    [HttpPut("host-extra-orders/{id:guid}/quantity")]
    [FeatureGate(FeatureFlags.GuestExtrasCart)]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> ChangeQuantity(Guid id, QuantityInput input, CancellationToken ct) =>
        Ok(await extras.ChangeQuantityAsync(Portal, id, input.Quantity, ct));

    [HttpPost("host-extra-orders/{id:guid}/authorization")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> ConfirmAuthorization(Guid id, CancellationToken ct) =>
        await extras.ConfirmAuthorizationAsync(Portal, id, ct) ? NoContent() : NotFound();

    [HttpDelete("host-extra-orders/{id:guid}")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct) =>
        await extras.ChangeStatusAsync(Portal.OrgId, Portal.BookingId, id, GuestHostExtraStatus.Cancelled, false, ct)
            ? NoContent() : NotFound();

    public sealed record OrderInput(int Quantity, Guid RequestId, [MaxLength(GuestHostExtraOrder.GuestNoteMaxLength)] string? Note = null);
    public sealed record CartInput([Required, MinLength(1), MaxLength(GuestHostExtraService.CartLimit)] Guid[] OrderIds);
    public sealed record QuantityInput([Range(1, 100)] int Quantity);
}
