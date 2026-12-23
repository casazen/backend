using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Bookings.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Bookings.Controllers;

[ApiController]
[Route("api")]
[FeatureGate(FeatureFlags.BookingLabels)]
[PrivateAnswer]
public sealed class BookingLabelsController(
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IBookingLabelService labels) : ControllerBase
{
    [HttpGet("booking-labels")]
    [Authorize(Policy = CasazenPolicies.BookingRead)]
    [ProducesResponseType(typeof(IReadOnlyList<BookingLabelUsage>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct) =>
        await this.HostScopeAsync(orgs, scopes, ct) is { } scope ? Ok(await labels.ListAsync(scope, ct)) : NotFound();

    [HttpPost("booking-labels")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(BookingLabelUsage), StatusCodes.Status201Created)]
    public async Task<IActionResult> Create([FromBody] BookingLabelRequest request, CancellationToken ct) =>
        await OrgWideAsync(ct) is { } scope
            ? StatusCode(StatusCodes.Status201Created, await labels.CreateAsync(scope, request.Name, request.Color, ct))
            : Forbid();

    [HttpPut("booking-labels/{labelId:guid}")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(BookingLabelUsage), StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(Guid labelId, [FromBody] BookingLabelRequest request, CancellationToken ct) =>
        await OrgWideAsync(ct) is { } scope ? Ok(await labels.UpdateAsync(scope, labelId, request.Name, request.Color, ct)) : Forbid();

    [HttpDelete("booking-labels/{labelId:guid}")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid labelId, CancellationToken ct)
    {
        if (await OrgWideAsync(ct) is not { } scope)
            return Forbid();
        await labels.DeleteAsync(scope.OrgId, labelId, ct);
        return NoContent();
    }

    [HttpGet("bookings/{bookingId:guid}/labels")]
    [Authorize(Policy = CasazenPolicies.BookingRead)]
    [ProducesResponseType(typeof(IReadOnlyList<BookingLabelView>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetForBooking(Guid bookingId, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, bookingId, BookingOperations.Read, ct);
        return check.Denied ?? Ok(await labels.GetForBookingAsync(check.Resource!.OrgId, bookingId, ct));
    }

    [HttpPut("bookings/{bookingId:guid}/labels")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(IReadOnlyList<BookingLabelView>), StatusCodes.Status200OK)]
    public async Task<IActionResult> PutForBooking(Guid bookingId, [FromBody] BookingLabelsRequest request, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, bookingId, BookingOperations.Write, ct);
        return check.Denied ?? Ok(await labels.ReplaceForBookingAsync(check.Resource!.OrgId, bookingId, request.LabelIds!, ct));
    }

    // The labels are shared by the whole org: only a caller who reaches every property may change them.
    private async Task<HostScope?> OrgWideAsync(CancellationToken ct) =>
        await this.HostScopeAsync(orgs, scopes, ct) is { IsOrgWide: true } scope ? scope : null;
}
