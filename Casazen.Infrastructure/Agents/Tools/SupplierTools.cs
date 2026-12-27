using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Cleaning;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record SupplierChoiceInput(Guid BookingId, Guid SupplierId, string? Start);

/// <summary>Asking one supplier for the cleaning after a stay, first or after another one: the same checks, whoever is asked.</summary>
public abstract class SupplierChoiceTool(CleaningDesk desk, IBookingCleaningAssignmentService assignments, IFeatureFlags features) : AgentTool<SupplierChoiceInput>
{
    protected abstract string Question { get; }

    protected abstract string DoneCode { get; }

    /// <summary>The refusal, or the code of a question to ask in any case, when somebody else already has the job. Both <c>null</c>: go on.</summary>
    protected abstract (string? Refusal, string? Ask) OnAnother(CleaningRequestFacts current);

    protected abstract Task LeaveAsync(CleaningRequestFacts current, AgentToolCall call, CancellationToken ct);

    protected override async Task<AgentToolResult> ExecuteAsync(SupplierChoiceInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LookOf(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);

        var cleaning = dossier.Case;
        if (!cleaning.IsDue)
            return Refused(BookingCleaningAssignRules.StayNotDue);
        if (cleaning.TeamTask is not null)
            return Refused(CleaningToolCodes.TeamDoesIt);
        // Asked once: a person who keeps the case is not asked again for each supplier.
        if (dossier.History.LeftToPerson && dossier.History.RefusedQuestions.Contains(CleaningToolCodes.TakenOver))
            return Refused(CleaningToolCodes.TakenOver);
        if (cleaning.Current is { } mine && mine.SupplierId == input.SupplierId)
            return Done(OutputOf(dossier, mine.Price), CleaningToolCodes.AlreadyRequested);

        var (refusal, ask) = cleaning.Current is { } other ? OnAnother(other) : (null, null);
        if (refusal is not null)
            return Refused(refusal, new { request = CleaningDesk.RequestOf(dossier) });

        if ((input.Start is null ? cleaning.Window.SuggestedStartUtc : Utc(input.Start, cleaning.TimeZone)) is not { } start)
            return Refused(input.Start is null ? CleaningToolCodes.NoTimeLeft : AgentReasons.ToolInputInvalid, new { window = CleaningDesk.WindowOf(dossier) });
        if (!cleaning.Window.Contains(start, start.AddMinutes(cleaning.Window.DurationMinutes)))
            return Refused(CleaningToolCodes.OutsideWindow, new { window = CleaningDesk.WindowOf(dossier) });

        // What the creation of the request would refuse is said here, before anybody is asked and before the request of the supplier that has the job is closed: a cleaning never
        // loses its supplier for one that could not be asked. The supplier is read as a request sent now would find it, so its calendar is read again when the request is real.
        if (start < dossier.Now)
            return Refused(BookingCleaningScheduleRules.StartInPast, new { window = CleaningDesk.WindowOf(dossier) });
        if (await desk.CandidateAsync(call.OrgId, cleaning, input.SupplierId, start, asSentNow: !call.DryRun, ct) is not { } supplier)
            return Refused(ServiceRequestErrorCodes.SupplierNotFound);
        if (supplier.Refused)
            return Refused(CleaningToolCodes.AlreadyRefused);
        // A try on a stay that is over leaves out the job that was really done: in the agenda of today its hour may still be taken by that very job.
        if (!supplier.Free && !dossier.LooksBack)
            return Refused(ServiceRequestErrorCodes.CommitmentConflict);

        var facts = CleaningDesk.Facts(cleaning, supplier.Name, start);
        if (call.DryRun)
        {
            var always = dossier.History.LeftToPerson ? CleaningToolCodes.TakenOver : supplier.ChargesCard ? CleaningToolCodes.ChargesCard : ask;
            return new AgentToolResult(
                always is null ? AgentStepOutcome.Ok : AgentStepOutcome.NeedsConfirmation,
                always ?? DoneCode,
                Confirmation: new AgentConfirmationRequest(always ?? Question, supplier.Price, cleaning.Currency, facts, null));
        }

        if (cleaning.Current is { } current)
            await LeaveAsync(current, call, ct);

        var askPrice = supplier.Price is null && !supplier.ChargesCard && features.IsOn(FeatureFlags.MarketplaceQuoteRequest);
        await assignments.AssignAsync(
            call.OrgId, input.BookingId, input.SupplierId, call.UserId, ct, new BookingCleaningDetails(HouseTime.Parse(HouseTime.Of(start, cleaning.TimeZone)), AskPrice: askPrice));

        var after = await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, CleaningLook.AsItIs, ct) ?? throw new InvalidOperationException("The stay went away while its cleaning was being asked.");
        return Done(OutputOf(after, supplier.Price), askPrice ? CleaningToolCodes.PriceAsked : DoneCode) with
        {
            Confirmation = new AgentConfirmationRequest(Question, supplier.Price, cleaning.Currency, facts, null),
            Evidence = CleaningDesk.Evidence(cleaning),
        };
    }

    // The amount is what was agreed here, not what the supplier answers later: that one needs its own yes.
    private static object OutputOf(CleaningDossier dossier, decimal? agreed) =>
        new { serviceRequestId = dossier.Case.Current?.Id, amount = agreed, request = CleaningDesk.RequestOf(dossier) };

    private static DateTime? Utc(string start, string? timeZone) => HouseTime.Parse(start) is { } local ? HouseTime.ToUtc(local, timeZone) : null;
}

public sealed class SupplierRequestTool(CleaningDesk desk, IBookingCleaningAssignmentService assignments, IFeatureFlags features) : SupplierChoiceTool(desk, assignments, features)
{
    public const string Name = "supplier.request";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, HostPermissions.ServiceRequestWrite, null, CleaningToolSchemas.BookingAndSupplier, AgentConfirmation.OverLimit,
        "Asks a supplier for the cleaning after this stay, at the price agreed for the house or, when there is none, waiting for its price. Use the suppliers of cleaning.find_window. "
        + "Refused when somebody already has the job: then use supplier.replace.");

    protected override string Question => Name;

    protected override string DoneCode => CleaningToolCodes.Requested;

    protected override (string? Refusal, string? Ask) OnAnother(CleaningRequestFacts current) => (CleaningToolCodes.AnotherHasIt, null);

    protected override Task LeaveAsync(CleaningRequestFacts current, AgentToolCall call, CancellationToken ct) => Task.CompletedTask;
}

public sealed class SupplierReplaceTool(CleaningDesk desk, IBookingCleaningAssignmentService assignments, IBookingCleaningScheduleService schedules, AppDbContext db, IFeatureFlags features)
    : SupplierChoiceTool(desk, assignments, features)
{
    public const string Name = "supplier.replace";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, HostPermissions.ServiceRequestWrite, null, CleaningToolSchemas.BookingAndSupplier, AgentConfirmation.OverLimit,
        "Takes the cleaning away from the supplier that has it and asks another one. For a supplier that does not answer, no longer works with CasaZen or cannot come at the new hours. "
        + "Taking it from a supplier that already accepted always asks the person first.");

    protected override string Question => Name;

    protected override string DoneCode => CleaningToolCodes.Replaced;

    protected override (string? Refusal, string? Ask) OnAnother(CleaningRequestFacts current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current.StartedAtUtc is not null || CleaningCaseRules.IsDone(current.Status) ? (CleaningToolCodes.AlreadyStarted, null)
            : current is { Status: not ServiceRequestStatus.Richiesto, SupplierActive: true } ? (null, CleaningToolCodes.ReplaceAccepted)
            : (null, null);
    }

    // Closed first, always: the first supplier must not find the job in its list while the second one takes it.
    protected override async Task LeaveAsync(CleaningRequestFacts current, AgentToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(call);

        var stay = await db.ServiceRequests.AsNoTracking().Where(request => request.Id == current.Id && request.OrgId == call.OrgId).Select(request => request.BookingId).FirstAsync(ct);
        var language = await db.Orgs.AsNoTracking().Where(org => org.Id == current.SupplierId).Select(org => org.DefaultLanguage).FirstOrDefaultAsync(ct);
        await schedules.CancelAsync(call.OrgId, stay!.Value, CleaningTexts.GivenToAnotherSupplier(language), call.UserId, ct);
    }
}

public sealed class SupplierRemindTool(CleaningDesk desk, IServiceRequestService requests, AgentSupplierNames names) : AgentTool<BookingInput>, IAgentToolModule
{
    public const string Name = "supplier.remind";

    // Answering a supplier is for who may write the house and for a plan with the requests to suppliers, as on the page of the request: asking for a cleaning is open to more
    // people and to every plan, as its own screen is.
    public string Module => "operations";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "property.write", null, CleaningToolSchemas.Booking, AgentConfirmation.Never,
        "Reminds the supplier that has not answered yet. Once is enough: after a reminder with no answer ask somebody else with supplier.replace.");

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LookOf(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);
        if (dossier.Case.Current is not { } request)
            return Refused(CleaningCaseCodes.NotRequested);
        if (request.Offer is not null)
            return Refused(CleaningToolCodes.OfferWaiting);
        if (request.Status != ServiceRequestStatus.Richiesto)
            return Refused(CleaningToolCodes.AlreadyRequested, new { request = CleaningDesk.RequestOf(dossier) });
        if (dossier.Now < request.RemindableFromUtc)
            return Refused(ServiceRequestErrorCodes.RemindTooSoon);

        var confirmation = new AgentConfirmationRequest(Name, null, null, CleaningDesk.Facts(dossier.Case, await names.OfAsync(request.SupplierId, ct), request.StartUtc), null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, CleaningToolCodes.Reminded, Confirmation: confirmation);

        await requests.RemindAsync(request.Id, call.OrgId, ct);
        return Done(new { serviceRequestId = request.Id }, CleaningToolCodes.Reminded) with { Confirmation = confirmation, Evidence = CleaningDesk.Evidence(dossier.Case) };
    }
}

public sealed record AcceptOfferInput(Guid BookingId, decimal? Amount);

public sealed class SupplierAcceptOfferTool(CleaningDesk desk, IServiceRequestService requests, AgentSupplierNames names) : AgentTool<AcceptOfferInput>, IAgentToolModule
{
    public const string Name = "supplier.accept_offer";

    public string Module => "operations";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "property.write", null,
        """
        {
          "type": "object",
          "properties": {
            "bookingId": { "type": "string", "format": "uuid", "description": "The stay the guests leave." },
            "amount": { "type": "number", "minimum": 0, "description": "The price you accept, exactly as cleaning.status shows it. Required when there is one." }
          },
          "required": ["bookingId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.OverLimit,
        "Accepts what the supplier answered: its price, another time, or the price it wrote when it took the job (priceToAgree). Over the limit of the automation it asks the person by itself: "
        + "propose it all the same instead of looking for reasons not to.");

    protected override async Task<AgentToolResult> ExecuteAsync(AcceptOfferInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LookOf(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);

        var cleaning = dossier.Case;
        if (cleaning.Current is not { } request || (request.Offer is null && !dossier.HasPriceToAgree))
            return Refused(CleaningToolCodes.NoOffer);

        var amount = request.Offer is { } sent ? sent.Amount : request.Price;
        if (amount != input.Amount && (amount is not null || input.Amount is not null))
            return Refused(CleaningToolCodes.OfferChanged, new { request = CleaningDesk.RequestOf(dossier) });
        if (request.Offer is { } proposed && !CleaningDesk.Fits(cleaning, proposed))
            return Refused(CleaningToolCodes.OutsideWindow, new { window = CleaningDesk.WindowOf(dossier), request = CleaningDesk.RequestOf(dossier) });

        var facts = CleaningDesk.Facts(cleaning, await names.OfAsync(request.SupplierId, ct), request.Offer?.StartUtc ?? request.StartUtc);
        if (amount is { } agreed)
            facts["amount"] = AgentAmounts.Format(agreed, request.Currency);
        var confirmation = new AgentConfirmationRequest(request.ChargesCard ? CleaningToolCodes.ChargesCard : Name, amount, request.Currency, facts, null);
        if (call.DryRun)
            return new AgentToolResult(request.ChargesCard ? AgentStepOutcome.NeedsConfirmation : AgentStepOutcome.Ok, CleaningToolCodes.OfferAccepted, Confirmation: confirmation);

        switch (request.Offer)
        {
            case { Kind: CleaningOfferKind.Price } price:
                await requests.AcceptQuoteAsync(request.Id, call.OrgId, price.SentAtUtc, ct);
                break;
            case { Kind: CleaningOfferKind.Time }:
                await requests.AcceptProposalAsync(request.Id, call.OrgId, ct);
                break;
        }

        return Done(new { serviceRequestId = request.Id, amount }, CleaningToolCodes.OfferAccepted) with { Confirmation = confirmation, Evidence = CleaningDesk.Evidence(cleaning) };
    }
}

public sealed class SupplierDeclineOfferTool(CleaningDesk desk, IServiceRequestService requests, AgentSupplierNames names) : AgentTool<BookingInput>, IAgentToolModule
{
    public const string Name = "supplier.decline_offer";

    public string Module => "operations";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "property.write", null, CleaningToolSchemas.Booking, AgentConfirmation.Never,
        "Turns down the price or the time the supplier proposed. The first request stays open: the supplier may still take it as it was. To ask somebody else use supplier.replace directly.");

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LookOf(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);
        if (dossier.Case.Current is not { Offer: { } offer } request)
            return Refused(CleaningToolCodes.NoOffer);

        var confirmation = new AgentConfirmationRequest(Name, null, null, CleaningDesk.Facts(dossier.Case, await names.OfAsync(request.SupplierId, ct), offer.StartUtc), null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, CleaningToolCodes.OfferDeclined, Confirmation: confirmation);

        if (offer.Kind == CleaningOfferKind.Price)
            await requests.RejectQuoteAsync(request.Id, call.OrgId, offer.SentAtUtc, ct);
        else
            await requests.RejectProposalAsync(request.Id, call.OrgId, ct);
        return Done(new { serviceRequestId = request.Id }, CleaningToolCodes.OfferDeclined) with { Confirmation = confirmation, Evidence = CleaningDesk.Evidence(dossier.Case) };
    }
}

/// <summary>The name of a supplier for the question a person reads. The AI works with identifiers.</summary>
public sealed class AgentSupplierNames(AppDbContext db)
{
    public Task<string?> OfAsync(Guid supplierId, CancellationToken ct) =>
        db.SupplierProfiles.AsNoTracking().Where(supplier => supplier.OrgId == supplierId).Select(supplier => (string?)supplier.LegalName).FirstOrDefaultAsync(ct);
}
