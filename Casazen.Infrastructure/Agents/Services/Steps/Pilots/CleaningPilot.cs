using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Infrastructure.Agents.Services.Memory;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Infrastructure.Agents.Services.Steps.Pilots.AgentPilotMove;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

/// <summary>
/// The cleaning between two stays: who is asked, reminded, replaced and paid what follows from the state of the request alone. The instructions of the specialist say the same rules in words,
/// for the flows whose text a person changed.
/// </summary>
internal static class CleaningPilot
{
    private const string Status = "cleaning.status";
    private const string Window = "cleaning.find_window";
    private const string Proof = "cleaning.proof";

    public static AgentPilotMove? NextOf(AgentPilotCase given)
    {
        if (given.BookingId is not { } bookingId)
            return null;
        if (given is { RulesAreEnough: true } && given.Has(GuestHouseNoticeTool.Name) && !given.Has(SupplierRequestTool.Name))
            return TellGuests(given, bookingId);

        var organizes = given.Knows(AgentSkillNames.CleaningOrganize) && given.Has(SupplierRequestTool.Name);
        if (!given.Has(Status) || !(organizes || given.Knows(AgentSkillNames.CleaningReview)))
            return null;

        var look = Do(Status, new { bookingId });
        if ((given.Last is null || given.CalledBack) && !given.IsFresh(look))
            return look;

        if (!organizes)
            return given.Last is { Tool: Status, Ok: true } && given.Has(Proof) ? Do(Proof, new { bookingId }) : null;

        // Whoever has to be asked is chosen from the window: the specialist finds it already read.
        if (given is not { RulesAreEnough: true, Language: { } language })
            return given.Last is { Tool: Status, Ok: true, Output: var output } && !output.IsTrueAt("teamDoesIt") && output.At("request") is null && given.Has(Window) ? Do(Window, new { bookingId }) : null;

        // A person who lowers the amount changes the rules of the case.
        return given.Turns.Any(turn => turn.Reason == AgentReasons.LimitedByPerson) ? null : new Work(given, bookingId, language).Next();
    }

    private static AgentPilotMove? TellGuests(AgentPilotCase given, Guid bookingId)
    {
        var tell = Do(GuestHouseNoticeTool.Name, new { bookingId, notice = GuestHouseNoticeTool.AgentWord(HouseNotice.Ready) });
        return given.Last switch
        {
            null => tell,
            _ when given.CalledBack => tell,
            { Tool: GuestHouseNoticeTool.Name, Ok: true } => Done(AgentPilotTexts.Get("GuestTold", given.Language)),
            { Tool: GuestHouseNoticeTool.Name, Reason: CleaningToolCodes.NobodyArrives or CleaningToolCodes.NoChannel or AgentReasons.ConfirmRejected } => Done(AgentPilotTexts.Get("GuestNotTold", given.Language)),
            _ => null,
        };
    }

    private sealed class Work(AgentPilotCase given, Guid bookingId, string language)
    {
        public AgentPilotMove? Next()
        {
            var last = given.Last!;
            return last switch
            {
                { Tool: Status, Ok: true } => AfterStatus(last),
                { Tool: Window, Ok: true } => Choose(last),
                { Tool: Status or Window } => null,
                { Ok: true } => Done(Say("CleaningDone")),
                { Tool: SupplierAcceptOfferTool.Name, Reason: CleaningToolCodes.OfferChanged } when Offered(last) is { } amount => Accept(amount),
                { Tool: SupplierRequestTool.Name, Reason: CleaningToolCodes.AnotherHasIt } when SupplierOf(last) is { } supplierId && given.Has(SupplierReplaceTool.Name) =>
                    Do(SupplierReplaceTool.Name, new { bookingId, supplierId }),
                { Reason: CleaningToolCodes.TakenOver } => Rejected(Say("CleaningTakenOver")),
                { Reason: CleaningToolCodes.NoTimeLeft } => Ask(Say("CleaningNoTime")),
                { Tool: CleaningAskProofTool.Name } => Ask(Say("CleaningProofAsked")),
                _ => LookFor(),
            };
        }

        private AgentPilotMove? AfterStatus(AgentPilotTurn status)
        {
            var output = status.Output;
            if (output.IsTrueAt("teamDoesIt"))
                return Done(Say("CleaningTeam"));
            if (output.At("request") is null)
                return LookFor();

            var accepted = output.TextAt("accepted", "code");
            if (output.At("request", "offer") is not null)
                return output.IsTrueAt("request", "offer", "fitsWindow") && !PersonRefused(Offered(status)) ? Accept(Offered(status)) : LookFor();
            if (output.IsTrueAt("request", "priceToAgree"))
                return PersonRefused(Offered(status)) ? LookFor() : Accept(Offered(status));
            if (accepted == CleaningCaseCodes.TimeChanged && output.TextAt("window", "suggestedStart") is { } start && given.Has(CleaningMoveTool.Name))
                return Do(CleaningMoveTool.Name, new { bookingId, start });
            if (accepted == CleaningCaseCodes.NoAnswer && output.IsTrueAt("request", "canRemind") && output.TextAt("request", "remindedAt") is null && given.Has(SupplierRemindTool.Name))
                return Do(SupplierRemindTool.Name, new { bookingId });
            if (accepted is CleaningCaseCodes.SupplierGone or CleaningCaseCodes.TimeChanged or CleaningCaseCodes.NoAnswer)
                return LookFor();
            if (output.TextAt("completed", "code") == CleaningCaseCodes.Late)
                return output.TextAt("proofAskedAt") is null && given.Has(CleaningAskProofTool.Name) ? Do(CleaningAskProofTool.Name, new { bookingId }) : Ask(Say("CleaningProofAsked"));
            return output.TextAt("photos", "code") switch
            {
                CleaningCaseCodes.PhotosMissing => Ask(Say("CleaningPhotosMissing")),
                CleaningCaseCodes.ListOpen => Ask(Say("CleaningListOpen")),
                _ => Done(Say("CleaningDone")),
            };
        }

        private AgentPilotMove? LookFor()
        {
            var window = Do(Window, new { bookingId });
            return given.IsFresh(window) && given.Latest(Window) is { Ok: true } known ? Choose(known) : given.Has(Window) ? window : null;
        }

        private AgentPilotMove? Choose(AgentPilotTurn window)
        {
            if (window.Output.At("suppliers") is null)
                return null;
            if (window.Output.TextAt("window", "suggestedStart") is not { } start)
                return Ask(Say("CleaningNoTime"));

            var day = DateOnly.TryParseExact(start.AsSpan(0, Math.Min(10, start.Length)), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? AgentMemoryVocabulary.DayTopic(date.DayOfWeek) : null;
            var best = window.Output.RowsAt("suppliers").Select(row => Supplier.From(row, given.MaxAmount, RestsOn(day)))
                .OfType<Supplier>()
                .Where(supplier => !CouldNotHave(supplier.Id))
                .OrderBy(supplier => supplier.Rests)
                .ThenByDescending(supplier => supplier.Preferred)
                .ThenByDescending(supplier => supplier.Free)
                .ThenByDescending(supplier => supplier.WithinLimit)
                .ThenBy(supplier => supplier.ChargesCard)
                .FirstOrDefault();
            // A list that was cut is not a list to choose from, unless nobody it leaves out could come before its first. What is kept is the head of the list of the screen, which
            // opens with the usual supplier: who is left out is never the usual one and comes after an equal one that is there.
            if (window.Output.At("suppliersLeftOut") is not null && !(best is { Rests: false } first && (first.Preferred || first is { Free: true, WithinLimit: true, ChargesCard: false })))
                return null;
            if (best is null)
                return Ask(Say("CleaningNobodyLeft"));

            var tool = given.Latest(Status)?.Output.At("request") is null ? SupplierRequestTool.Name : SupplierReplaceTool.Name;
            return given.Has(tool) ? Do(tool, new { bookingId, supplierId = best.Id }) : null;
        }

        private AgentPilotMove? Accept(decimal? amount) =>
            !given.Has(SupplierAcceptOfferTool.Name) ? null
            : amount is null ? Do(SupplierAcceptOfferTool.Name, new { bookingId })
            : Do(SupplierAcceptOfferTool.Name, new { bookingId, amount });

        private bool PersonRefused(decimal? amount) =>
            given.Turns.Any(turn => turn is { Tool: SupplierAcceptOfferTool.Name, Reason: AgentReasons.ConfirmRejected } && turn.Input.NumberAt("amount") <= amount);

        private bool CouldNotHave(Guid supplierId) =>
            given.Turns.Any(turn => turn is { Tool: SupplierRequestTool.Name or SupplierReplaceTool.Name, Ok: false, Reason: not (CleaningToolCodes.OutsideWindow or CleaningToolCodes.AnotherHasIt) }
                                    && SupplierOf(turn) == supplierId);

        private Func<Guid, bool> RestsOn(string? day) => supplierId =>
            day is not null && given.Memories.Any(memory => memory.Value.Code == AgentMemoryCodes.SupplierDayOff && memory.SubjectId == supplierId && memory.Value.Facts?.GetValueOrDefault(AgentHabitObserver.DayFact) == day);

        private string Say(string key) => AgentPilotTexts.Get(key, language);

        // The price to answer: the one just offered, or the one the supplier wrote when it took the job.
        private static decimal? Offered(AgentPilotTurn turn) =>
            turn.Output.At("request", "offer") is not null ? turn.Output.NumberAt("request", "offer", "amount")
            : turn.Output.IsTrueAt("request", "priceToAgree") ? turn.Output.NumberAt("request", "price")
            : null;

        private static Guid? SupplierOf(AgentPilotTurn turn) => Guid.TryParse(turn.Input.TextAt("supplierId"), out var id) ? id : null;
    }

    private sealed record Supplier(Guid Id, bool Rests, bool Preferred, bool Free, bool WithinLimit, bool ChargesCard)
    {
        public static Supplier? From(JsonElement? row, decimal? maxAmount, Func<Guid, bool> rests) =>
            row.IsTrueAt("refused") || row.IsTrueAt("askedBefore") || !Guid.TryParse(row.TextAt("supplierId"), out var id)
                ? null
                : new Supplier(id, rests(id), row.IsTrueAt("preferred"), row.IsTrueAt("free"), row.NumberAt("price") is not { } price || price <= maxAmount, row.IsTrueAt("chargesCard"));
    }
}
