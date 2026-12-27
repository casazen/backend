using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record HouseNoticeInput(Guid BookingId, HouseNotice Notice);

public sealed class GuestHouseNoticeTool(CleaningDesk desk, IHouseNoticeSender notices, AgentToolReach reach) : AgentTool<HouseNoticeInput>
{
    public const string Name = "guests.send_house_notice";

    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "booking.write", null,
        """
        {
          "type": "object",
          "properties": {
            "bookingId": { "type": "string", "format": "uuid", "description": "The stay the guests leave, the same one as the cleaning. The guests who arrive are found from it." },
            "notice": { "enum": ["ready", "late"], "description": "ready: the house is clean. late: the cleaning is planned to end after the arrival." }
          },
          "required": ["bookingId", "notice"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Tells the guests who arrive today that the house is ready, or that it will be late. CasaZen writes the message, in their language, with the hour it knows. 'ready' is refused until the "
        + "cleaning is closed with its photos; 'late' always asks the person first.");

    protected override async Task<AgentToolResult> ExecuteAsync(HouseNoticeInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.OpenAsync(call.OrgId, input.BookingId, call.RunId, LooksBack(call), ct) is not { } dossier)
            return Refused(BookingCleaningAssignRules.BookingNotFound);
        if (dossier.ArrivesSameDay is not { } next || dossier.Case.Window.NextArrivalUtc is not { } arrival)
            return Refused(CleaningToolCodes.NobodyArrives);

        var notice = AgentWord(input.Notice);
        if (dossier.History.WasTold(Name, notice))
            return Done(new { notice }, CleaningToolCodes.AlreadyInformed);

        var from = arrival;
        if (input.Notice == HouseNotice.Late)
        {
            if (dossier.Case.Current?.EndUtc is not { } end || end <= arrival)
                return Refused(CleaningToolCodes.NotLate);
            from = new DateTime((end.Ticks + Quarter.Ticks - 1) / Quarter.Ticks * Quarter.Ticks, DateTimeKind.Utc);
        }
        else if (!dossier.IsReady)
        {
            return Refused(CleaningToolCodes.NotReady);
        }

        var houses = await reach.OfAsync(call, ct);
        if (!await notices.CanReachAsync(houses.Host, next, ct))
            return Refused(CleaningToolCodes.NoChannel);

        var late = input.Notice == HouseNotice.Late;
        var confirmation = new AgentConfirmationRequest(late ? CleaningToolCodes.HouseLate : Name, null, null, CleaningDesk.Facts(dossier.Case, null, from), null);
        if (call.DryRun)
            return new AgentToolResult(late ? AgentStepOutcome.NeedsConfirmation : AgentStepOutcome.Ok, CleaningToolCodes.Informed, Confirmation: confirmation);

        var local = TimeZoneInfo.ConvertTimeFromUtc(from, RomeCalendar.ZoneOf(dossier.Case.TimeZone));
        await notices.SendAsync(houses.Host, next, input.Notice, TimeOnly.FromDateTime(local), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(call.IdempotencyKey))), ct);
        return Done(new { notice, enterFrom = HouseTime.Of(from, dossier.Case.TimeZone) }, CleaningToolCodes.Informed) with
        {
            Confirmation = confirmation,
            Evidence = [new AgentEvidence("booking", $"/app/short-rent/bookings/{next:D}")],
        };
    }

    internal static string AgentWord(HouseNotice notice) => notice == HouseNotice.Late ? "late" : "ready";
}
