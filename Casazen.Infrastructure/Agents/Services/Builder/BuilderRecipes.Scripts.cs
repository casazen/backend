using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

internal static partial class BuilderRecipes
{
    // A supplier that answered, or a job that was closed, between the list and the call is not a failure of the evening.
    private const string SilentSuppliers =
        """
        const HOURS = 4;
        const waiting = casazen.supplier.requests({ state: 'waiting', category: 'cleaning', limit: 50 }).requests
          .filter(job => job.bookingId && !job.remindedAt && Date.now() - Date.parse(job.askedAt) >= HOURS * 3600000)
          .slice(0, 40);
        let reminded = 0;
        for (const job of waiting) {
          try {
            casazen.supplier.remind({ bookingId: job.bookingId });
            reminded++;
          } catch (error) {
            if (error.code === 'tool.disabled') throw error;
          }
        }
        return reminded === 0 ? { nothingToDo: true } : { reminded };
        """;

    private const string SupplierPayments =
        """
        const finished = casazen.supplier.requests({ state: 'completed', limit: 40 }).requests;
        let prepared = 0;
        for (const job of finished) {
          try {
            casazen.supplier.payment.prepare({ serviceRequestId: job.serviceRequestId });
            prepared++;
          } catch (error) {
            if (error.code === 'tool.disabled') throw error;
          }
        }
        return prepared === 0 ? { nothingToDo: true } : { prepared };
        """;

    // The nights looked at are as many as the days between one Monday and the next: with more of them a night would get the discount twice.
    private const string EmptyNights =
        """
        const PERCENT = -10;
        const NIGHTS = 7;
        const day = after => new Date(Date.now() + after * 86400000).toISOString().slice(0, 10);
        const calendar = casazen.calendar.availability({ from: day(1), to: day(NIGHTS + 1) });
        const houses = calendar.properties.filter(house => house.free.length > 0).map(house => house.propertyId).slice(0, 10);
        if (houses.length === 0) return { nothingToDo: true };
        const change = { propertyIds: houses, from: day(1), to: day(NIGHTS), how: 'percent', value: PERCENT };
        const seen = casazen.pricing.propose(change);
        if (seen.changedNights === 0) return { nothingToDo: true };
        casazen.pricing.apply({ ...change, proposal: seen.proposal });
        return { houses: houses.length, changedNights: seen.changedNights };
        """;

    // Once the stay has begun its dates cannot be offered any more, so the night after it is looked at before the arrival.
    private const string FreeNight =
        """
        const longer = { bookingId: input.case.bookingId, addNights: 1 };
        const look = casazen.stays.checkChange(longer);
        if (!look.canOffer || look.houseRule || look.lastOffer) return { nothingToDo: true };
        const offer = casazen.stays.offerChange(longer);
        return { departure: offer.departure, until: offer.until };
        """;

    private const string FileReceipts =
        """
        const filed = casazen.compliance.proof.attach({});
        return filed.receipts === 0 ? { nothingToDo: true } : { receipts: filed.receipts, stays: filed.stays };
        """;

    private const string Arrivals =
        """
        const list = casazen.bookings.arrivals({ days: 7 }).arrivals;
        if (list.length === 0) return { nothingToDo: true };
        const line = ({ booking, enterFrom }) => `${booking.checkIn} ${enterFrom} · ${booking.property} · ${booking.guests} GUESTS`;
        return { arrivals: list.length, summary: list.slice(0, 20).map(line).join('\n') };
        """;

    private const string FinishedJobs =
        """
        const DAYS = 7;
        const KIND = KINDS;
        const since = new Date(Date.now() - DAYS * 86400000).toISOString().slice(0, 10);
        const dayOf = job => (job.end ?? job.start ?? job.askedAt).slice(0, 10);
        const finished = ['completed', 'paid'].flatMap(state => casazen.supplier.requests({ state, from: since, limit: 50 }).requests)
          .sort((one, other) => dayOf(one).localeCompare(dayOf(other)));
        if (finished.length === 0) return { nothingToDo: true };
        const houses = Object.fromEntries(casazen.properties.list({ onlyActive: false }).properties.map(house => [house.propertyId, house.name]));
        const line = job => `${dayOf(job)} · ${houses[job.propertyId] ?? ''} · ${KIND[job.category] ?? job.category}`;
        return { jobs: finished.length, summary: finished.slice(0, 20).map(line).join('\n') };
        """;

    // The platform takes no more photos of a job that is closed: what is missing is shown to a person, and the supplier is not asked for it.
    private const string MissingPhotos =
        """
        const stay = input.case.bookingId;
        if (!stay) return { nothingToDo: true };
        let proof;
        try {
          proof = casazen.cleaning.proof({ bookingId: stay });
        } catch (error) {
          if (error.code === 'tool.disabled') throw error;
          return { nothingToDo: true };
        }
        if (proof.serviceRequestId !== input.case.serviceRequestId || !proof.completedAt || proof.photosMissing === 0) return { nothingToDo: true };
        return { photosMissing: proof.photosMissing, summary: `MISSING: ${proof.photosMissing}` };
        """;

    // The question is how a flow shows something to a person: a list nobody has to open would stay in the history of the flow.
    private static Written Shown(RecipeWords words, AgentFlowTrigger start, string code, IReadOnlyList<string> functions)
    {
        var script = ScriptStep(words, functions);
        var seen = new AgentFlowStep
        {
            Key = SeenStep,
            Kind = AgentStepKind.Confirm,
            After = [Step],
            When = $"step.{Step}.ok",
            Name = words.Both("Name"),
            Message = words["Question"],
            Input = [Step],
        };
        return new Written(
            DefinitionOf(words, start, [script, seen], []),
            [new AgentScriptDraft(Step, code, words["Explains"], script.Tools)], []);
    }
}
