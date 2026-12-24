using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory.GuestRegistration;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Compliance;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Controllers;

/// <summary>
/// What the host does on a booking from the console (PC-07, A2-07, A2-08): price a stay, change a booking, register the
/// arrival and check out (CO-08, A5-08: one domain path, <see cref="IStayLifecycleService"/>, for the arrival, the
/// check-out wizard and <c>POST /check-out</c>).
/// Cancellation with refunds is <see cref="BookingCancellationController"/>; the confirmation of a pending booking (entered
/// by hand, or a "pay at the property" request) is the single <c>POST /api/bookings/{id}/approve</c> of
/// <see cref="BookingApprovalController"/>.
/// TN-3: the tenant filter hides a booking or property of another org (404); on a visible one the caller needs
/// <c>booking.write</c> on its property (owner, or org-wide role), otherwise 404 as well. Domain errors are ProblemDetails
/// with the codes of <see cref="BookingErrorCodes"/> (FD-05).
/// </summary>
[ApiController]
[Route("api/bookings")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
public class BookingLifecycleController(
    IBookingService bookingService,
    IHostBookingService hostBookings,
    IStayLifecycleService stayLifecycle,
    IComplianceWizardService complianceWizard,
    IPropertyService propertyService,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IStringLocalizer<SharedResources> localizer,
    ILogger<BookingLifecycleController> logger,
    OtaChannelActionPolicy channelPolicy) : ControllerBase
{
    [HttpPost("quote")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(DirectBookingQuoteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DirectBookingQuoteResponse>> Quote(
        [FromBody] HostBookingQuoteRequest request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var property = await propertyService.GetPropertyAsync(request.PropertyId);
        if (property is null ||
            !await authorizationService.IsAuthorizedAsync(User, HostResource.ForProperty(property), BookingOperations.Write))
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "PropertyNotFound");

        var quote = await bookingService.PriceHostStayAsync(
            property,
            request.CheckInDate!.Value,
            request.CheckOutDate!.Value,
            request.NumberOfGuests - request.NumberOfChildren,
            request.NumberOfChildren,
            request.ChildrenAges,
            cancellationToken: cancellationToken);
        return Ok(DirectBookingQuoteResponse.From(quote));
    }

    /// <summary>
    /// Changes dates, guests (minors and their ages included) and notes of a booking. Replaces the old PUT that bound the
    /// EF entity (A2-07): any other field of the body, such as status or prices, is ignored. Dates and guests change only
    /// for bookings entered by the host and confirmed ones of the booking site, before the check-in; the price is computed again
    /// (tourist tax included) and new dates that overlap another booking or a calendar block answer 409 <c>booking_dates_unavailable</c>.
    /// For a booking of the booking site the money follows the price (E08/F02/US01/T01, NF-75): the answer is the booking and a
    /// <c>settlement</c> block (<c>action</c>: refund, chargeSavedCard, paymentLink, none; <c>state</c>). When Stripe refuses the refund
    /// or the charge nothing is saved: 422 <c>booking_settlement_failed</c>. <c>POST /api/bookings/{id}/edit-quote</c> says it beforehand. An edit
    /// whose money moves (a refund, the saved card charged, a payment link) also needs <c>payment.write</c> on the property, like the cancellation
    /// and the payment endpoints: 403 <c>booking_edit_payment_permission_required</c> otherwise, before anything is done; the edits that move no money
    /// need <c>booking.write</c> only.
    /// </summary>
    [HttpPut("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(UpdateBookingResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<UpdateBookingResponse>> Update(
        Guid id,
        [FromBody] UpdateBookingRequest request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        // Money moves (a refund, the saved card charged, a payment link) only for who may handle it, as the cancellation and the payment endpoints:
        // payment.write on the property. The plan is worked out before anything is done; the service checks the plan it really makes again under
        // the lock of the booking, so a plan that changed meanwhile never moves money without the permission.
        var update = ToUpdate(id, request);
        var canMoveMoney = await CanAccessAsync(id, PaymentOperations.Write, cancellationToken, logDenial: false);
        if (!canMoveMoney)
        {
            var plan = await hostBookings.QuoteEditAsync(update, cancellationToken);
            if (plan.Action != BookingSettlementAction.None)
                return EditPaymentPermissionMissing();
        }

        var result = await hostBookings.UpdateAsync(update with { CanMoveMoney = canMoveMoney }, cancellationToken);
        var response = BookingMapper.Fill(new UpdateBookingResponse(), result.Booking, DateTime.UtcNow, channelPolicy);
        response.Settlement = BookingEditSettlementDto.From(result.Settlement);
        return Ok(response);
    }

    /// <summary>
    /// What <c>PUT /api/bookings/{id}</c> would do with the same body, worked out and not done (E08/F02/US01/T01, NF-75): the new total, what the guest
    /// has paid, the difference and the action on it (<c>refund</c>, <c>chargeSavedCard</c>, <c>paymentLink</c>, <c>none</c>), so the host reads it
    /// before confirming. The same checks and errors as the edit; nothing is saved or sent to Stripe. <c>booking.write</c> on the property of the
    /// booking (404 for a booking of another org or out of the caller's reach) and, because it shows what the guest paid and what the money comes to,
    /// <c>payment.read</c> (403 <c>booking_edit_payment_permission_required</c>), as the quote of the cancellation.
    /// </summary>
    [HttpPost("{id:guid}/edit-quote")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(BookingEditQuoteDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<BookingEditQuoteDto>> QuoteEdit(
        Guid id,
        [FromBody] UpdateBookingRequest request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        if (!await CanAccessAsync(id, PaymentOperations.Read, cancellationToken))
            return EditPaymentPermissionMissing();

        var quote = await hostBookings.QuoteEditAsync(ToUpdate(id, request), cancellationToken);
        return Ok(BookingEditQuoteDto.From(quote));
    }

    private HostBookingUpdate ToUpdate(Guid id, UpdateBookingRequest request) =>
        new(
            id,
            request.CheckInDate!.Value,
            request.CheckOutDate!.Value,
            request.NumberOfGuests,
            request.NumberOfChildren,
            request.ChildrenAges,
            request.SpecialRequests,
            new OtaAmountsInput(request.OtaCommission, request.OtaNetAmount, request.OtaPaidAmount, request.OtaBalanceAmount),
            User.GetUserId());

    /// <summary>
    /// "Registra arrivo": the host records that the guest arrived. A confirmed booking becomes checked in from its
    /// check-in day to its check-out day (Europe/Rome); a registration on a later day of the stay is not an error. The
    /// Alloggiati communication is scheduled. Incomplete guest data do not block the arrival:
    /// <c>guestDataComplete</c> tells the client to send the host to complete them.
    /// 409 <c>booking_already_checked_in</c> / <c>booking_not_confirmed</c>, 422 <c>booking_arrival_too_early</c> /
    /// <c>booking_arrival_after_departure</c>.
    /// </summary>
    [HttpPost("{id:guid}/check-in")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(ArrivalRegisteredResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ArrivalRegisteredResponse>> CheckIn(Guid id, CancellationToken cancellationToken)
    {
        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        var arrival = await stayLifecycle.RegisterArrivalAsync(id, cancellationToken);
        var response = BookingMapper.Fill(new ArrivalRegisteredResponse(), arrival.Booking, DateTime.UtcNow, channelPolicy);
        response.GuestDataComplete = arrival.GuestDataComplete;
        return Ok(response);
    }

    /// <summary>
    /// Check-out of a stay, with the rules of the check-out wizard (same domain path): a checked-in stay from its
    /// check-in day (an early departure is allowed), or a confirmed booking with <c>registerArrival: true</c>, which
    /// registers the arrival in the same transaction. Only the status changes, not the dates, so a stay of any length can
    /// be checked out (A2-08). 409 <c>booking_arrival_not_registered</c> when the arrival was never registered.
    /// </summary>
    [HttpPost("{id:guid}/check-out")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(BookingResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<BookingResponseDto>> CheckOut(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] StayCheckOutRequest? request,
        CancellationToken cancellationToken)
    {
        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        var checkedOut = await stayLifecycle.CheckOutAsync(
            id,
            new StayCheckOut(request?.RegisterArrival ?? false),
            cancellationToken);
        return Ok(BookingMapper.ToResponse(checkedOut, channelPolicy));
    }

    /// <summary>
    /// Opens the check-out wizard: same rules as <c>POST /check-out</c>. With <c>registerArrival: true</c> a confirmed
    /// booking whose arrival was never registered is checked in first ("registra arrivo e procedi"). Returns the 5
    /// steps (CO-17) with the progress saved: opened again, on the web or in the app, the wizard resumes where it was.
    /// </summary>
    [HttpPost("{id:guid}/checkout-wizard/start")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(CheckoutWizardDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CheckoutWizardDto>> StartCheckoutWizard(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] StayCheckOutRequest? request,
        CancellationToken cancellationToken)
    {
        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        var state = await complianceWizard.StartCheckoutWizardAsync(
            id,
            request?.RegisterArrival ?? false,
            cancellationToken);
        return Ok(MapCheckoutWizard(state));
    }

    [HttpGet("{id:guid}/checkout-wizard")]
    [ProducesResponseType(typeof(CheckoutWizardDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CheckoutWizardDto>> GetCheckoutWizard(Guid id, CancellationToken cancellationToken)
    {
        if (!await CanAccessAsync(id, BookingOperations.Read, cancellationToken))
            return BookingNotFound();

        return Ok(MapCheckoutWizard(await complianceWizard.GetCheckoutWizardAsync(id, cancellationToken)));
    }

    /// <summary>
    /// The history of a booking (SR-05a, SR-D17): what happened, in order, and what is waiting right now, for the booking sheet and its
    /// drawer. There is no event log: the entries are derived from the timestamps the booking keeps (<c>createdAt</c>,
    /// <c>confirmedAt</c>, <c>arrivedAt</c>, <c>checkedOutAt</c>, <c>cancelledAt</c>) and the rows tied to it (payments and refunds, the
    /// check-in link, the Alloggiati communication); one confirmed, cancelled or checked out before the time was kept is there with
    /// <c>at: null</c>, never with an invented time. The steps still to come are not entries. Each entry is
    /// <c>{ kind, at, state, data }</c>: the title is the kind, the words are the client's. The amounts of payments and refunds only for a
    /// caller with <c>payment.read</c> (the entry is there without the figure); no name and no email of the guest anywhere. 404 for a
    /// booking the caller cannot reach (another org, or a property outside its scope).
    /// </summary>
    [HttpGet("{id:guid}/timeline")]
    [ProducesResponseType(typeof(BookingTimelineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BookingTimelineDto>> GetTimeline(
        Guid id,
        [FromServices] IBookingTimelineService timeline,
        [FromServices] IFeatureFlags features,
        [FromServices] IHostScopeResolver hostScopes,
        CancellationToken cancellationToken)
    {
        var resource = await hostResources.ForBookingAsync(id, cancellationToken);
        if (resource is null || !await authorizationService.IsAuthorizedAsync(User, resource, BookingOperations.Read))
            return BookingNotFound();

        var includeAmounts = (await authorizationService.AuthorizeAsync(User, CasazenPolicies.PaymentRead)).Succeeded;
        var operations = features.IsEnabled(FeatureFlags.BookingTimelineOperations);
        var canReadProperty = operations && await authorizationService.IsAuthorizedAsync(User, resource, PropertyOperations.Read);
        var scope = canReadProperty ? await hostScopes.ResolveHostScopeAsync(User, resource.OrgId, cancellationToken) : null;
        var events = await timeline.GetAsync(id, includeAmounts, cancellationToken,
            includeOperations: operations,
            includeServices: scope is not null,
            includeRoutines: scope is { IsOrgWide: true } && features.IsEnabled(FeatureFlags.Routines),
            includeAgreedTimes: operations);
        if (events is null) return BookingNotFound();
        if (operations)
        {
            // The guest portal actions have stricter access rules than the base booking timeline.
            var changes = features.IsEnabled(FeatureFlags.GuestPortal)
                && await authorizationService.IsAuthorizedAsync(User, resource, BookingOperations.Write);
            var extras = changes && (await authorizationService.AuthorizeAsync(User, CasazenPolicies.GuestPortalManage)).Succeeded;
            events = events.Where(e => e.Kind switch
            {
                BookingTimelineKind.GuestExtraRequested => extras,
                BookingTimelineKind.GuestChangeRequested or BookingTimelineKind.GuestChangeAccepted or BookingTimelineKind.GuestChangeDeclined => changes,
                _ => true,
            }).ToList();
        }
        return Ok(BookingTimelineDto.From(id, events));
    }

    [HttpPut("{id:guid}/checkout-wizard/progress")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(CheckoutWizardDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CheckoutWizardDto>> SaveCheckoutProgress(
        Guid id,
        [FromBody] SaveCheckoutProgressRequest request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        if (!CheckoutWizardSteps.TryParse(request.CurrentStep, out var step))
        {
            return this.ApiProblem(
                StatusCodes.Status422UnprocessableEntity, BookingErrorCodes.CheckoutStepInvalid, "CheckoutStepInvalid");
        }

        var state = await complianceWizard.SaveCheckoutProgressAsync(
            id,
            new StayCheckoutProgress(
                step,
                request.DepartureConfirmed,
                request.CleaningChoice,
                request.SupplierOrgId,
                request.ServiceCategory,
                request.ServiceNotes,
                request.TouristTaxCollection,
                request.PropertyReady,
                request.PropertyNotes)
            {
                TouristTaxNotDueReason = request.TouristTaxNotDueReason,
            },
            cancellationToken);
        return Ok(MapCheckoutWizard(state));
    }

    [HttpPost("{id:guid}/checkout-wizard/complete")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(CompleteCheckoutWizardResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CompleteCheckoutWizardResponse>> CompleteCheckoutWizard(
        Guid id,
        [FromBody] CompleteCheckoutWizardRequest request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        var userId = User.GetUserId();
        if (string.IsNullOrEmpty(userId))
            return Unauthorized();

        var state = await complianceWizard.CompleteCheckoutWizardAsync(
            id,
            userId,
            new CompleteCheckoutWizardInput(
                request.ConfirmDeparture,
                request.SupplierOrgId,
                request.ServiceNotes,
                request.ServiceCategory,
                request.RegisterArrival)
            {
                CleaningChoice = request.CleaningChoice,
                TouristTaxCollection = request.TouristTaxCollection,
                TouristTaxNotDueReason = request.TouristTaxNotDueReason,
                PropertyReady = request.PropertyReady,
                PropertyNotes = request.PropertyNotes,
            },
            cancellationToken);

        return Ok(new CompleteCheckoutWizardResponse
        {
            PropertyReady = state.PropertyReady,
            BookingStatus = state.Booking.Status.ToString(),
            ServiceRequestId = state.Checkout?.CleaningRequestId,
            Wizard = MapCheckoutWizard(state),
        });
    }

    /// <summary>
    /// The host declares ready the property of a stay already checked out (the turnover left open in the cockpit,
    /// CO-17). Idempotent. 409 <c>checkout_not_completed</c> before the check-out.
    /// </summary>
    [HttpPost("{id:guid}/checkout-wizard/property-ready")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(CheckoutWizardDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CheckoutWizardDto>> ConfirmPropertyReady(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ConfirmPropertyReadyRequest? request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        if (!await CanWriteAsync(id, cancellationToken))
            return BookingNotFound();

        var state = await complianceWizard.ConfirmPropertyReadyAsync(id, request?.Notes, cancellationToken);
        return Ok(MapCheckoutWizard(state));
    }

    private CheckoutWizardDto MapCheckoutWizard(CheckoutWizardState state)
    {
        var booking = state.Booking;
        var checkout = state.Checkout;
        var checkedOut = booking.Status == BookingStatus.CheckedOut;
        return new CheckoutWizardDto
        {
            BookingId = booking.Id,
            BookingStatus = booking.Status.ToString(),
            CurrentStep = CheckoutWizardSteps.IdOf(state.CurrentStep),
            StartedAt = booking.CheckoutWizardStartedAt,
            CompletedAt = checkout?.CompletedAt,
            Steps = state.Steps.Select(s => new ComplianceActivationStepDto
            {
                Id = s.Id,
                Label = s.LabelKey is null ? s.Label : localizer[s.LabelKey].Value,
                Status = s.Status,
                Blocker = s.Blocker,
                Message = s.MessageKey is null
                    ? s.Message
                    : localizer[s.MessageKey, s.MessageArgs?.ToArray() ?? []].Value,
            }).ToList(),
            Stay = new CheckoutStayDto
            {
                GuestName = $"{booking.Guest.FirstName} {booking.Guest.LastName}".Trim(),
                PropertyId = booking.PropertyId,
                PropertyName = booking.Property.Name,
                PropertyCity = booking.Property.City,
                CheckInDate = booking.CheckInDate,
                CheckOutDate = booking.CheckOutDate,
                Nights = Math.Max(0, (booking.CheckOutDate.Date - booking.CheckInDate.Date).Days),
                NumberOfGuests = booking.NumberOfGuests,
                NumberOfAdults = booking.NumberOfAdults,
                NumberOfChildren = booking.NumberOfChildren,
                ArrivedAt = booking.ArrivedAt,
                Source = booking.Source.ToString(),
                DepartureConfirmed = checkedOut || checkout?.DepartureConfirmed == true,
                DepartureRegisteredAt = checkout?.DepartureConfirmedAt ?? booking.CheckedOutAt,
            },
            Alloggiati = new CheckoutAlloggiatiDto
            {
                Status = state.Alloggiati.Status,
                Sent = state.Alloggiati.Sent,
                DeadlineAt = state.Alloggiati.DeadlineAt,
                IsOverdue = state.Alloggiati.IsOverdue,
                DataComplete = state.Alloggiati.DataComplete,
            },
            Cleaning = new CheckoutCleaningDto
            {
                Choice = checkout?.CleaningChoice,
                SupplierOrgId = checkout?.CleaningSupplierOrgId,
                Category = checkout?.CleaningCategory,
                Notes = checkout?.CleaningNotes,
                RequestId = checkout?.CleaningRequestId,
                Proposal = state.CleaningProposal is { } proposal
                    ? new CheckoutCleaningProposalDto
                    {
                        SupplierOrgId = proposal.SupplierOrgId,
                        SupplierName = proposal.SupplierName,
                        StartsAt = proposal.StartsAtUtc,
                        Price = proposal.PriceCents / 100m,
                        Currency = proposal.Currency,
                        ChargedToOwner = proposal.ChargedToOwner,
                    }
                    : null,
            },
            TouristTax = new CheckoutTouristTaxDto
            {
                RecordedAmount = state.TouristTax.RecordedAmount,
                Currency = StayCurrency.ForProperty(booking.Property),
                CollectedWithOnlinePayment = state.TouristTax.CollectedWithOnlinePayment,
                Collection = state.TouristTax.Collection,
                NotDueReason = state.TouristTax.NotDueReason,
            },
            PropertyReady = new CheckoutPropertyReadyDto
            {
                Ready = checkedOut ? state.PropertyReady : checkout?.PropertyReady,
                ReadyAt = checkout?.PropertyReadyAt,
                Notes = checkout?.PropertyNotes,
            },
            GuestNotification = new CheckoutGuestNotificationDto
            {
                Kind = state.GuestNotification?.Kind ?? GuestNotificationKind.Alloggiati,
                SwissState = state.GuestNotification?.SwissState,
                ArrivalDay = state.GuestNotification?.ArrivalDay ?? DateOnly.FromDateTime(booking.CheckInDate),
                DueAt = state.GuestNotification?.DueAtUtc,
            },
        };
    }

    private Task<bool> CanWriteAsync(Guid bookingId, CancellationToken cancellationToken) =>
        CanAccessAsync(bookingId, BookingOperations.Write, cancellationToken);

    private async Task<bool> CanAccessAsync(
        Guid bookingId,
        HostOperationRequirement operation,
        CancellationToken cancellationToken,
        bool logDenial = true)
    {
        var booking = await bookingService.GetBookingAsync(bookingId);
        if (booking is null)
            return false;

        var property = await hostResources.ForPropertyAsync(booking.PropertyId, cancellationToken);
        if (property is null)
            return false;

        if (await authorizationService.IsAuthorizedAsync(User, property with { OrgId = booking.OrgId }, operation))
            return true;

        // A denial that only asks "may this caller also move money?" is not an event (the edit goes on without money): no warning for it.
        if (logDenial)
        {
            logger.LogWarning(
                "User {UserId} denied {Permission} on booking {BookingId}", User.GetUserId(), operation.PermissionKey, bookingId);
        }

        return false;
    }

    private ObjectResult BookingNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "BookingNotFound");

    private ObjectResult EditPaymentPermissionMissing() =>
        this.ApiProblem(StatusCodes.Status403Forbidden, BookingErrorCodes.EditPaymentPermissionRequired, "BookingEditPaymentPermissionRequired");
}
