using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record CleaningMoveInput(Guid BookingId, string Start);

public sealed class CleaningMoveTool(CleaningDesk desk, IBookingCleaningScheduleService schedules, AgentSupplierNames names) : AgentTool<CleaningMoveInput>
{
    public const string Name = "cleaning.move";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, HostPermissions.ServiceRequestWrite, null,
        """
        {
          "type": "object",
          "properties": {
            "bookingId": { "type": "string", "format": "uuid", "description": "The stay the guests leave." },
            "start": { "type": "string", "pattern": "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}$", "description": "The new start on the clock of the house, for example 2026-07-04T10:30." }
          },
          "required": ["bookingId", "start"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Moves the cleaning to another time with the same supplier, who is told. For a stay that changed its dates or hours. If the supplier has another job then, it is refused: ask somebody else.");

    protected override async Task<AgentToolResult> ExecuteAsync(CleaningMoveInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LooksBack(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);

        var cleaning = dossier.Case;
        if (cleaning.Current is not { } request)
            return Refused(CleaningCaseCodes.NotRequested);
        if (request.StartedAtUtc is not null || CleaningCaseRules.IsDone(request.Status))
            return Refused(CleaningToolCodes.AlreadyStarted);
        if (request.Offer is not null)
            return Refused(CleaningToolCodes.OfferWaiting);
        if (HouseTime.Parse(input.Start) is not { } local)
            return Refused(AgentReasons.ToolInputInvalid);

        var start = HouseTime.ToUtc(local, cleaning.TimeZone);
        if (start == request.StartUtc)
            return Done(new { serviceRequestId = request.Id, request = CleaningDesk.RequestOf(dossier) }, CleaningToolCodes.Moved);
        if (!cleaning.Window.Contains(start, start.AddMinutes(cleaning.Window.DurationMinutes)))
            return Refused(CleaningToolCodes.OutsideWindow, new { window = CleaningDesk.WindowOf(dossier) });

        var confirmation = new AgentConfirmationRequest(Name, null, null, CleaningDesk.Facts(cleaning, await names.OfAsync(request.SupplierId, ct), start), null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, CleaningToolCodes.Moved, Confirmation: confirmation);

        await schedules.MoveAsync(call.OrgId, input.BookingId, local, call.UserId, ct);
        return Done(new { serviceRequestId = request.Id, start = input.Start }, CleaningToolCodes.Moved) with { Confirmation = confirmation, Evidence = CleaningDesk.Evidence(cleaning) };
    }
}

public sealed class CleaningAskProofTool(CleaningDesk desk, ICleaningProofReminder reminder, AgentSupplierNames names) : AgentTool<BookingInput>
{
    public const string Name = "cleaning.ask_proof";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, HostPermissions.ServiceRequestWrite, null, CleaningToolSchemas.Booking, AgentConfirmation.Never,
        "Asks the supplier, when its job should be over, to add the missing photos and close it. Only once for each job: if nothing comes back a person has to look at it.");

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LooksBack(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);
        if (dossier.Case.Current is not { } request)
            return Refused(CleaningCaseCodes.NotRequested);
        if (CleaningCaseRules.IsDone(request.Status))
            return Refused(request.Proof.MissingPhotos == 0 ? CleaningCaseCodes.PhotosPresent : CleaningCaseCodes.PhotosMissing);
        if (dossier.ProofAskedAt is not null)
            return Refused(CleaningToolCodes.ProofAlreadyAsked);
        if (!CleaningCaseRules.IsLate(request, dossier.Now))
            return Refused(CleaningToolCodes.TooEarlyForProof);

        var confirmation = new AgentConfirmationRequest(Name, null, null, CleaningDesk.Facts(dossier.Case, await names.OfAsync(request.SupplierId, ct), request.EndUtc), null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, CleaningToolCodes.ProofAsked, Confirmation: confirmation);

        await reminder.AskAsync(call.OrgId, request.Id, ct);
        return Done(new { serviceRequestId = request.Id, photosMissing = request.Proof.MissingPhotos }, CleaningToolCodes.ProofAsked) with
        {
            Confirmation = confirmation,
            Evidence = CleaningDesk.Evidence(dossier.Case),
        };
    }
}
