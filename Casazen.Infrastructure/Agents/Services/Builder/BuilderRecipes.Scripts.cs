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

    // The nights looked at are as many as the days between one Monday and the next: with more of them a night would get the discount twice. Only a largest drop allows more.
    private const string EmptyNights =
        """
        const plan = STRATEGY;
        const PERCENT = { fill: -15, balanced: -10, price: -5 }[plan.priority] ?? -10;
        const NIGHTS = plan.maxDropPercent ? plan.lastMinuteDays ?? 7 : Math.min(7, plan.lastMinuteDays ?? 7);
        const day = after => new Date(Date.now() + after * 86400000).toISOString().slice(0, 10);
        const houses = casazen.calendar.availability({ from: day(1), to: day(NIGHTS + 1) }).properties.filter(house => house.free.length > 0).map(house => house.propertyId);
        let changedNights = 0;
        for (let at = 0; at < houses.length; at += 10) {
          const change = { propertyIds: houses.slice(at, at + 10), from: day(1), to: day(NIGHTS), how: 'percent', value: PERCENT };
          const seen = casazen.pricing.propose(change);
          if (seen.changedNights === 0) continue;
          casazen.pricing.apply({ ...change, proposal: seen.proposal });
          changedNights += seen.changedNights;
        }
        return changedNights === 0 ? { nothingToDo: true } : { changedNights };
        """;

    // A gap longer than the minimum stay sells by itself, and a shorter one nobody can book.
    private const string FillGaps =
        """
        const NIGHTS = 60;
        const day = after => new Date(Date.now() + after * 86400000).toISOString().slice(0, 10);
        const houses = casazen.properties.list({}).properties.map(house => house.propertyId);
        let changedNights = 0;
        for (let at = 0; at < houses.length; at += 10) {
          const change = { propertyIds: houses.slice(at, at + 10), from: day(1), to: day(NIGHTS), how: 'fillGaps' };
          const seen = casazen.calendar.proposeRules(change);
          if (seen.changedNights === 0) continue;
          casazen.calendar.applyRules({ ...change, proposal: seen.proposal });
          changedNights += seen.changedNights;
        }
        return changedNights === 0 ? { nothingToDo: true } : { changedNights };
        """;

    // One week at a time, a different one every Monday: a night is raised once.
    private const string FullHouses =
        """
        const plan = STRATEGY;
        const OCCUPANCY = plan.targetOccupancyPercent ?? 70;
        const PERCENT = { fill: 5, balanced: 10, price: 15 }[plan.priority] ?? 10;
        const day = after => new Date(Date.now() + after * 86400000).toISOString().slice(0, 10);
        const week = { from: day(8), to: day(14) };
        const houses = casazen.properties.list({}).properties.map(house => house.propertyId);
        let changedNights = 0;
        for (let at = 0; at < houses.length; at += 10) {
          const full = casazen.calendar.outlook({ ...week, propertyIds: houses.slice(at, at + 10) }).houses
            .filter(house => house.free > 0 && house.occupancy >= OCCUPANCY).map(house => house.propertyId);
          if (full.length === 0) continue;
          const change = { propertyIds: full, ...week, how: 'percent', value: PERCENT };
          const seen = casazen.pricing.propose(change);
          if (seen.changedNights === 0) continue;
          casazen.pricing.apply({ ...change, proposal: seen.proposal });
          changedNights += seen.changedNights;
        }
        return changedNights === 0 ? { nothingToDo: true } : { changedNights };
        """;

    // One campaign a run: the approval queue holds one waiting for each group, and nobody reads three e-mails of the same week.
    private const string QuietWeeks =
        """
        const OCCUPANCY = 40;
        const MONTHS = { it: ['gennaio', 'febbraio', 'marzo', 'aprile', 'maggio', 'giugno', 'luglio', 'agosto', 'settembre', 'ottobre', 'novembre', 'dicembre'], en: ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'] };
        const WORDS = SAY;
        const day = after => new Date(Date.now() + after * 86400000).toISOString().slice(0, 10);
        const weeks = { from: day(21), to: day(60) };
        const houses = casazen.properties.list({}).properties.map(house => house.propertyId);
        const quiet = [];
        for (let at = 0; at < houses.length; at += 10) {
          quiet.push(...casazen.calendar.outlook({ ...weeks, propertyIds: houses.slice(at, at + 10) }).houses.filter(house => house.free > 0 && house.occupancy < OCCUPANCY));
        }
        const written = quiet.length === 0 ? [] : casazen.marketing.campaigns({}).campaigns
          .filter(one => one.status !== 'failed' && (one.sentAt ?? one.scheduledAt ?? day(0)) >= day(-30)).map(one => one.segmentId);
        for (const { propertyId } of quiet.sort((one, other) => one.occupancy - other.occupancy).slice(0, 5)) {
          const group = casazen.marketing.audiences({ propertyId }).groups.find(one => one.key === `property-${propertyId.replaceAll('-', '')}`);
          if (!group || written.includes(group.segmentId)) continue;
          const { reachable, language } = casazen.marketing.audiences({ segmentId: group.segmentId, propertyId });
          if (reachable === 0) continue;
          const date = value => `${Number(value.slice(8))} ${MONTHS[language][Number(value.slice(5, 7)) - 1]}`;
          const { subject, text } = WORDS[language];
          casazen.marketing.prepareCampaign({ segmentId: group.segmentId, propertyId, template: 'house-newsletter', subject, text: text.replace('FROM', date(weeks.from)).replace('TO', date(weeks.to)) });
          return { prepared: 1, guests: reachable };
        }
        return { nothingToDo: true };
        """;

    // An event begins in the week looked at once only, so its guests are written to once.
    private const string EventInvitation =
        """
        const MONTHS = { it: ['gennaio', 'febbraio', 'marzo', 'aprile', 'maggio', 'giugno', 'luglio', 'agosto', 'settembre', 'ottobre', 'novembre', 'dicembre'], en: ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'] };
        const day = after => new Date(Date.now() + after * 86400000).toISOString().slice(0, 10);
        const lasts = one => (Date.parse(one.to) - Date.parse(one.from)) / 86400000 + 1;
        const events = (casazen.revenue.strategy({ from: day(42), to: day(48) }).periods ?? []).filter(one => one.demand === 'high' && one.from >= day(42) && one.from <= day(48) && lasts(one) <= 10);
        let prepared = 0;
        for (const event of events) {
          const asked = event.propertyIds ? { propertyIds: event.propertyIds.slice(0, 10) } : {};
          const [house] = casazen.calendar.outlook({ from: event.from, to: event.to, ...asked }).houses.filter(one => one.free > 0).sort((one, other) => other.free - one.free);
          if (!house) continue;
          const { propertyId } = house;
          const group = casazen.marketing.audiences({ propertyId }).groups.find(one => one.key === `property-${propertyId.replaceAll('-', '')}`);
          if (!group) continue;
          const { reachable, language } = casazen.marketing.audiences({ segmentId: group.segmentId, propertyId });
          if (reachable === 0) continue;
          const date = value => `${Number(value.slice(8))} ${MONTHS[language][Number(value.slice(5, 7)) - 1]}`;
          const campaign = casazen.marketing.prepareCampaign({ segmentId: group.segmentId, propertyId, template: 'local-event', offer: { eventName: event.name, eventDate: `${date(event.from)} – ${date(event.to)}` } });
          if (!campaign.already) prepared += 1;
        }
        return prepared === 0 ? { nothingToDo: true } : { prepared };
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
