using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Infrastructure.GuestPortal.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.GuestPortal.Controllers;

[ApiController]
[Route("api/guest-extra-requests")]
[Authorize(Policy = CasazenPolicies.BookingWrite)]
[FeatureGate(FeatureFlags.GuestExtraRequestInbox)]
[PrivateAnswer]
public sealed class GuestExtraRequestsController(
    IOrgContextResolver orgs, IHostScopeResolver scopes, IHostResourceLookup resources, IAuthorizationService authorization,
    GuestExtraRequestInbox inbox, GuestHostExtraService extras) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? tab, [FromQuery] Guid? bookingId, CancellationToken ct)
    {
        if (!TryTab(tab, out var selected)) return BadRequest();
        if (await ScopeAsync(ct) is not { } scope) return NotFound();
        var (items, counts) = await inbox.ListAsync(scope, selected, bookingId, ct);
        return Ok(new { items, counts });
    }

    [HttpGet("count")]
    public async Task<IActionResult> Count(CancellationToken ct) =>
        await ScopeAsync(ct) is { } scope ? Ok(new { pending = await inbox.PendingAsync(scope, ct) }) : NotFound();

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) =>
        await ScopeAsync(ct) is { } scope && await inbox.GetAsync(scope, id, ct) is { } item ? Ok(item) : NotFound();

    [HttpPost("{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, ApproveInput? input, CancellationToken ct) =>
        DecideAsync(id, (orgId, bookingId) => extras.ChangeStatusAsync(orgId, bookingId, id, GuestHostExtraStatus.CapturePending, true, ct,
            string.IsNullOrWhiteSpace(input?.AgreedTime) ? null : input.AgreedTime.Trim()), ct);

    [HttpPost("{id:guid}/decline")]
    public Task<IActionResult> Decline(Guid id, DeclineInput input, CancellationToken ct) =>
        DecideAsync(id, (orgId, bookingId) => extras.ChangeStatusAsync(orgId, bookingId, id, GuestHostExtraStatus.Declined, true, ct,
            declineReason: input.Reason, declineMessage: input.Message), ct);

    [HttpPost("{id:guid}/withdraw")]
    public Task<IActionResult> Withdraw(Guid id, CancellationToken ct) =>
        DecideAsync(id, (orgId, bookingId) => extras.WithdrawApprovalAsync(orgId, bookingId, id, ct), ct);

    private async Task<IActionResult> DecideAsync(Guid id, Func<Guid, Guid, Task<bool>> decide, CancellationToken ct)
    {
        if (await ScopeAsync(ct) is not { } scope || await inbox.BookingOfAsync(scope, id, ct) is not { } bookingId)
            return NotFound();
        var booking = await resources.ForBookingAsync(bookingId, ct);
        if (booking is null || booking.OrgId != scope.OrgId || !await authorization.IsAuthorizedAsync(User, booking, BookingOperations.Write))
            return NotFound();
        if (!await decide(scope.OrgId, bookingId))
            return NotFound();
        return await inbox.GetAsync(scope, id, ct) is { } item ? Ok(item) : NotFound();
    }

    private async Task<HostScope?> ScopeAsync(CancellationToken ct) =>
        await orgs.GetOrProvisionOrgIdAsync(ct) is { } orgId ? await scopes.ResolveHostScopeAsync(User, orgId, ct) : null;

    private static bool TryTab(string? value, out GuestExtraRequestTab tab)
    {
        tab = GuestExtraRequestTab.Todo;
        return string.IsNullOrEmpty(value) ||
            (Enum.TryParse(value, ignoreCase: true, out tab) && Enum.IsDefined(tab) && !int.TryParse(value, out _));
    }

    public sealed record ApproveInput([RegularExpression("^([01][0-9]|2[0-3]):[0-5][0-9]$")] string? AgreedTime = null);

    public sealed record DeclineInput(
        [property: JsonConverter(typeof(JsonStringEnumConverter<GuestExtraDeclineReason>))]
        [Required, EnumDataType(typeof(GuestExtraDeclineReason))] GuestExtraDeclineReason? Reason,
        [MaxLength(GuestHostExtraOrder.DeclineMessageMaxLength)] string? Message = null);
}
