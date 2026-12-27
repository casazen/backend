using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;

namespace Casazen.Infrastructure.Agents.Tools;

internal static class CleaningToolSchemas
{
    public const string Booking =
        """
        {
          "type": "object",
          "properties": { "bookingId": { "type": "string", "format": "uuid", "description": "The stay the guests leave." } },
          "required": ["bookingId"],
          "additionalProperties": false
        }
        """;

    public const string BookingAndSupplier =
        """
        {
          "type": "object",
          "properties": {
            "bookingId": { "type": "string", "format": "uuid", "description": "The stay the guests leave." },
            "supplierId": { "type": "string", "format": "uuid" },
            "start": { "type": "string", "pattern": "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}$", "description": "On the clock of the house, for example 2026-07-04T10:30. The suggested start when missing." }
          },
          "required": ["bookingId", "supplierId"],
          "additionalProperties": false
        }
        """;
}

public sealed class CleaningFindWindowTool(CleaningDesk desk) : AgentTool<BookingInput>
{
    public override AgentToolDescriptor Descriptor { get; } = new(
        "cleaning.find_window", 1, AgentToolEffect.Read, HostPermissions.ServiceRequestWrite, null, CleaningToolSchemas.Booking, AgentConfirmation.Never,
        "When the house can be cleaned between this departure and the next arrival, and who can do it: price agreed for this house, whether the supplier is free, whether it already refused "
        + "this cleaning. Suppliers come in the order to prefer. A missing price means the supplier will answer with its own.")
    {
        Gives = "{window: {now, departure, earliestStart, latestEnd, durationMinutes, suggestedStart?, nextArrival?}, currency, suppliers: [{supplierId, preferred, ownSupplier, price?, chargesCard, free, freeFrom?, refused, askedBefore}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LookOf(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);
        if (!dossier.Case.IsDue)
            return Refused(BookingCleaningAssignRules.StayNotDue);

        var zone = dossier.Case.TimeZone;
        var offered = await desk.CandidatesAsync(call.OrgId, dossier.Case, ct);
        return Done(new
        {
            window = CleaningDesk.WindowOf(dossier),
            currency = dossier.Case.Currency,
            suppliers = offered.Shown.Select(supplier => new
            {
                supplierId = supplier.SupplierId,
                preferred = supplier.Preferred,
                ownSupplier = supplier.Own,
                price = supplier.Price,
                chargesCard = supplier.ChargesCard,
                free = supplier.Free,
                freeFrom = HouseTime.Of(supplier.FreeFromUtc, zone),
                refused = supplier.Refused,
                askedBefore = supplier.AskedBefore,
            }).ToList(),
            // The name every list that was cut says it with: whoever reads it knows these are not all the suppliers.
            suppliersLeftOut = offered.LeftOut > 0 ? offered.LeftOut : (int?)null,
        });
    }
}

public sealed class CleaningStatusTool(CleaningDesk desk) : AgentTool<BookingInput>
{
    public override AgentToolDescriptor Descriptor { get; } = new(
        "cleaning.status", 1, AgentToolEffect.Read, HostPermissions.ServiceRequestWrite, null, CleaningToolSchemas.Booking, AgentConfirmation.Never,
        "How the cleaning after this stay is going: the request that is open, its price, hours and offer, and what is still missing. Codes: cleaning.no_answer means remind or replace, "
        + "cleaning.time_changed means the job no longer fits between the two stays, cleaning.supplier_gone means the supplier no longer works with CasaZen. priceToAgree means the supplier "
        + "took the job writing its own price.")
    {
        Gives = "{window: {departure, latestEnd, nextArrival?}, teamDoesIt, request?: {serviceRequestId, supplierId, state, start?, end?, price?, askedAt?, offer?: {amount?, start?, end?}}, accepted: {ok?, code}, completed: {ok?, code}, photos: {ok?, code}}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LookOf(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);

        var cleaning = dossier.Case;
        return Done(new
        {
            window = CleaningDesk.WindowOf(dossier),
            teamDoesIt = cleaning.TeamTask is not null,
            request = CleaningDesk.RequestOf(dossier),
            accepted = VerdictOf(CleaningCaseRules.AcceptedOf(cleaning, dossier.Now, priceAllowed: true)),
            completed = VerdictOf(CleaningCaseRules.CompletedOf(cleaning, dossier.Now, dossier.ProofAskedAt)),
            photos = VerdictOf(dossier.Proof),
            proofAskedAt = HouseTime.Of(dossier.ProofAskedAt, cleaning.TimeZone),
            refusedBy = cleaning.RefusedBy,
            askedBefore = cleaning.AskedBefore,
        });
    }

    private static object VerdictOf(CleaningVerdict verdict) => new { ok = verdict.Passed, code = verdict.Code };
}

public sealed class CleaningProofTool(CleaningDesk desk) : AgentTool<BookingInput>
{
    public override AgentToolDescriptor Descriptor { get; } = new(
        "cleaning.proof", 1, AgentToolEffect.Read, HostPermissions.ServiceRequestWrite, null, CleaningToolSchemas.Booking, AgentConfirmation.Never,
        "The proof the supplier left of the cleaning: number of photos before and after against those required, points of the list done, hours of start and end. Never the photos themselves.")
    {
        Gives = "{serviceRequestId, state, photosBefore, photosBeforeRequired, photosAfter, photosAfterRequired, photosMissing, listDone, listTotal, hasReport, startedAt?, completedAt?, completedInTime?}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LookOf(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);
        if (dossier.Case.Current is not { } request)
            return Refused(CleaningCaseCodes.NotRequested);

        var (proof, zone) = (request.Proof, dossier.Case.TimeZone);
        return Done(new
        {
            serviceRequestId = request.Id,
            state = SupplierRequestStates.Of(request.Status),
            photosBefore = proof.PhotosBefore,
            photosBeforeRequired = proof.RequiredBefore,
            photosAfter = proof.PhotosAfter,
            photosAfterRequired = proof.NeededAfter,
            photosMissing = proof.MissingPhotos,
            listDone = proof.ChecklistDone,
            listTotal = proof.ChecklistTotal,
            hasReport = proof.HasReport,
            planned = new { start = HouseTime.Of(request.StartUtc, zone), end = HouseTime.Of(request.EndUtc, zone) },
            startedAt = HouseTime.Of(request.StartedAtUtc, zone),
            completedAt = HouseTime.Of(request.CompletedAtUtc, zone),
            completedInTime = request.CompletedAtUtc is { } completed ? completed <= dossier.Case.Window.LatestEndUtc : (bool?)null,
            proofAskedAt = HouseTime.Of(dossier.ProofAskedAt, zone),
        }) with
        { Evidence = CleaningDesk.Evidence(dossier.Case) };
    }
}
