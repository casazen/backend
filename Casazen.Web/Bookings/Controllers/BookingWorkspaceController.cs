using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Enums;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Documents;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Bookings.DTOs;
using Casazen.Web.Bookings.Mapping;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Bookings.Controllers;

[ApiController]
[Route("api/bookings/{id:guid}")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[FeatureGate(FeatureFlags.BookingWorkspace)]
[PrivateAnswer]
public sealed class BookingWorkspaceController(
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IBookingWorkspaceService workspace,
    IBookingNoteService notes,
    IBookingChargeService charges,
    IPdfDocumentRenderer pdf,
    IStringLocalizer<SharedResources> t) : ControllerBase
{
    [HttpGet("money")]
    public async Task<IActionResult> Money(Guid id, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        if (!await authorization.IsAuthorizedAsync(User, check.Resource!, PaymentOperations.Read)) return Forbid();
        var money = await workspace.GetMoneyAsync(check.Resource!.OrgId, id, ct);
        return money is null ? BookingNotFound() : Ok(BookingMoneyDto.From(money, kind => t[$"BookingMoneyLine{kind}"].Value));
    }

    [HttpPost("charges")]
    [Authorize(Policy = CasazenPolicies.PaymentWrite)]
    public async Task<IActionResult> AddCharge(Guid id, [FromBody] BookingChargeRequest request, CancellationToken ct)
    {
        var check = await WritableMoneyAsync(id, ct);
        if (check.Denied is not null) return check.Denied;
        var charge = await charges.AddAsync(check.OrgId, id, new BookingChargeInput(request.Name, request.Amount), User.GetUserId()!, ct);
        return StatusCode(StatusCodes.Status201Created, BookingMoneyChargeDto.From(charge));
    }

    [HttpDelete("charges/{chargeId:guid}")]
    [Authorize(Policy = CasazenPolicies.PaymentWrite)]
    public async Task<IActionResult> RemoveCharge(Guid id, Guid chargeId, CancellationToken ct)
    {
        var check = await WritableMoneyAsync(id, ct);
        if (check.Denied is not null) return check.Denied;
        await charges.RemoveAsync(check.OrgId, id, chargeId, ct);
        return NoContent();
    }

    [HttpPost("charges/{chargeId:guid}/collect")]
    [Authorize(Policy = CasazenPolicies.PaymentWrite)]
    public async Task<IActionResult> CollectCharge(Guid id, Guid chargeId, [FromBody] BookingChargeCollectRequest request, CancellationToken ct)
    {
        var check = await WritableMoneyAsync(id, ct);
        if (check.Denied is not null) return check.Denied;
        var charge = await charges.CollectAsync(check.OrgId, id, chargeId, new BookingChargeCollection(request.Method!.Value, request.ReceivedOn), ct);
        return Ok(BookingMoneyChargeDto.From(charge));
    }

    [HttpPost("charges/{chargeId:guid}/payment-link")]
    [Authorize(Policy = CasazenPolicies.PaymentWrite)]
    public async Task<IActionResult> ShareChargeLink(Guid id, Guid chargeId, [FromBody] BookingChargeLinkRequest request, CancellationToken ct)
    {
        var check = await WritableMoneyAsync(id, ct);
        if (check.Denied is not null) return check.Denied;
        return Ok(await charges.ShareLinkAsync(check.OrgId, id, chargeId, request.Send, User.GetUserId()!, ct));
    }

    [HttpGet("summary.pdf")]
    public async Task<IActionResult> SummaryPdf(Guid id, [FromQuery] string? lang, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        var facts = await workspace.GetSummaryAsync(check.Resource!.OrgId, id, ct);
        if (facts is null) return BookingNotFound();
        var withAmounts = await authorization.IsAuthorizedAsync(User, check.Resource!, PaymentOperations.Read);

        var previous = CultureInfo.CurrentUICulture;
        var culture = lang switch
        {
            "en" => CultureInfo.GetCultureInfo("en"),
            "it" => CultureInfo.GetCultureInfo("it"),
            _ => previous.TwoLetterISOLanguageName == "en" ? CultureInfo.GetCultureInfo("en") : CultureInfo.GetCultureInfo("it"),
        };
        byte[] bytes;
        try
        {
            CultureInfo.CurrentUICulture = culture;
            bytes = pdf.Render(BookingSummaryPdf.Build(facts, withAmounts, t, culture));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
        var prefix = culture.TwoLetterISOLanguageName == "en" ? "booking" : "prenotazione";
        return File(bytes, "application/pdf", $"{prefix}-{facts.BookingCode}.pdf");
    }

    [HttpGet("notes")]
    public async Task<IActionResult> ListNotes(Guid id, [FromQuery] BookingNoteAudience? audience, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        var caller = await CallerAsync();
        var list = await notes.ListAsync(check.Resource!.OrgId, id, audience, ct);
        return Ok(list.Select(n => BookingNoteDto.From(n, caller)).ToList());
    }

    [HttpPost("notes")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    public async Task<IActionResult> CreateNote(Guid id, [FromBody] BookingNoteCreateRequest request, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        var caller = await CallerAsync();
        var note = await notes.CreateAsync(check.Resource!.OrgId, id, request.Audience, request.Text, caller, ct);
        return StatusCode(StatusCodes.Status201Created, BookingNoteDto.From(note, caller));
    }

    [HttpPut("notes/{noteId:guid}")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    public async Task<IActionResult> UpdateNote(Guid id, Guid noteId, [FromBody] BookingNoteUpdateRequest request, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        var caller = await CallerAsync();
        return Ok(BookingNoteDto.From(await notes.UpdateAsync(check.Resource!.OrgId, id, noteId, request.Text, caller, ct), caller));
    }

    [HttpDelete("notes/{noteId:guid}")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    public async Task<IActionResult> DeleteNote(Guid id, Guid noteId, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        await notes.DeleteAsync(check.Resource!.OrgId, id, noteId, await CallerAsync(), ct);
        return NoContent();
    }

    private async Task<(IActionResult? Denied, Guid OrgId)> WritableMoneyAsync(Guid id, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Write, ct);
        if (check.Denied is not null)
            return (check.Denied, Guid.Empty);
        return await authorization.IsAuthorizedAsync(User, check.Resource!, PaymentOperations.Write)
            ? (null, check.Resource!.OrgId)
            : (Forbid(), Guid.Empty);
    }

    private async Task<BookingNoteAuthor> CallerAsync() => new(
        User.GetUserId() ?? string.Empty,
        (await authorization.AuthorizeAsync(User, CasazenPolicies.OrgBillingAdmin)).Succeeded);

    private ObjectResult BookingNotFound() => this.ApiProblem(StatusCodes.Status404NotFound, "booking_not_found", "BookingNotFound");
}
