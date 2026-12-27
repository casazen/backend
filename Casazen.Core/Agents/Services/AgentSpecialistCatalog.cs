using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Services;

public static class AgentSpecialistKeys
{
    public const string Coordinator = "coordinator";
    public const string Bookings = "bookings";
    public const string Guests = "guests";
    public const string Cleaning = "cleaning";
    public const string Quality = "quality";
    public const string Prices = "prices";
    public const string Revenue = "revenue";
    public const string Accounting = "accounting";
    public const string Properties = "properties";
    public const string Compliance = "compliance";
    public const string Marketing = "marketing";
}

public sealed record AgentSpecialist(string Key, IReadOnlyList<string> Skills, IReadOnlyList<string> Tools)
{
    // The coordinator is the engine itself: it orders the steps and applies the limits, and never asks a model.
    public bool UsesAi => Key != AgentSpecialistKeys.Coordinator;
}

/// <summary>
/// Who works in a flow. A step of an agent takes the skills and the tools of its specialist, or fewer. What it must never do alone is not only written in its skill: its tools cannot
/// do it, or ask a person.
/// </summary>
public static class AgentSpecialistCatalog
{
    public static IReadOnlyList<AgentSpecialist> All { get; } =
    [
        new(AgentSpecialistKeys.Coordinator, [], []),
        new(
            AgentSpecialistKeys.Bookings,
            [AgentSkillNames.Bookings, AgentStaySkillNames.NewStay, AgentStaySkillNames.ChangeStay],
            [
                "bookings.search", "bookings.list", "bookings.get", "bookings.arrivals", "calendar.availability", "properties.list", "properties.get", "bookings.quote", "bookings.create",
                "stays.check_change", "stays.offer_change", "stays.say_not_possible",
            ]),
        new(
            AgentSpecialistKeys.Guests,
            [AgentSkillNames.GuestRequests, AgentSkillNames.GuestNotice, AgentStaySkillNames.Converse, AgentStaySkillNames.WriteGuide],
            [
                "guests.requests", "bookings.get", "bookings.arrivals", "properties.get", "guests.send_house_notice", "guests.read_message", "guests.house_info", "guests.reply",
                "stays.check_change", "guide.status", "guide.save_section",
            ]),
        new(
            AgentSpecialistKeys.Cleaning,
            [AgentSkillNames.CleaningOrganize],
            [
                "cleaning.status", "cleaning.find_window", "cleaning.proof", "supplier.request", "supplier.remind", "supplier.replace", "supplier.accept_offer", "supplier.decline_offer",
                "cleaning.move", "cleaning.ask_proof", "guests.requests",
            ]),
        new(AgentSpecialistKeys.Quality, [AgentSkillNames.CleaningReview], ["cleaning.status", "cleaning.proof", "cleaning.ask_proof", "guests.requests"]),
        new(AgentSpecialistKeys.Prices, [AgentSkillNames.Prices], ["calendar.availability", "bookings.search", "properties.list", "properties.get", "pricing.propose", "pricing.apply"]),
        // Apart from the prices: every function a specialist holds is paid for at each call, and a price is changed far more often than a rule of the calendar.
        new(
            AgentSpecialistKeys.Revenue,
            [AgentSkillNames.Revenue],
            [
                "calendar.outlook", "calendar.propose_rules", "calendar.apply_rules", "pricing.stay_discounts", "pricing.set_stay_discounts", "revenue.strategy", "properties.list",
                "properties.get",
            ]),
        new(
            AgentSpecialistKeys.Accounting,
            [AgentSkillNames.Accounting],
            ["owners.list", "owners.payments", "owners.statement", "owners.report", "bookings.search", "supplier.requests", "supplier.payment.prepare", "properties.list"]),
        new(
            AgentSpecialistKeys.Properties,
            [AgentSkillNames.Properties],
            [
                "properties.missing", "properties.create", "properties.update", "properties.set_cin", "properties.read_document", "properties.publish", "properties.list", "properties.get",
                "activities.list", "supplier.requests",
            ]),
        new(AgentSpecialistKeys.Compliance, [AgentSkillNames.Compliance], ["compliance.expected", "istat.outcome.fetch", "bookings.get", "properties.get", "activities.list"]),
        new(
            AgentSpecialistKeys.Marketing,
            [AgentSkillNames.Marketing],
            ["marketing.audiences", "marketing.campaigns", "calendar.availability", "properties.list", "marketing.prepare_campaign", "revenue.strategy"]),
    ];

    /// <summary>Who does the work of a flow, for the counts by specialist: the one of the first step of an agent. A flow with no agent is the engine at work.</summary>
    public static string Of(AgentFlowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        foreach (var step in definition.Steps.Where(step => step.Kind == AgentStepKind.Agent))
        {
            var found = All.FirstOrDefault(specialist => specialist.Skills.Intersect(step.Skills, StringComparer.Ordinal).Any())
                        ?? All.Where(specialist => specialist.Tools.Intersect(step.Tools, StringComparer.Ordinal).Any())
                            .MaxBy(specialist => specialist.Tools.Intersect(step.Tools, StringComparer.Ordinal).Count());
            if (found is not null)
                return found.Key;
        }

        return AgentSpecialistKeys.Coordinator;
    }

    public static AgentSpecialist? Find(string key) => All.FirstOrDefault(specialist => string.Equals(specialist.Key, key, StringComparison.Ordinal));
}

public static class AgentSkillNames
{
    public const string CleaningOrganize = "cleaning.organize";
    public const string CleaningReview = "cleaning.review";
    public const string GuestRequests = "guests.read_requests";
    public const string GuestNotice = "guests.inform";
    public const string Bookings = "bookings.assist";
    public const string Prices = "prices.assist";
    public const string Revenue = "revenue.assist";
    public const string Accounting = "accounting.assist";
    public const string Properties = "properties.assist";
    public const string Compliance = "compliance.assist";
    public const string Marketing = "marketing.assist";
}

/// <summary>What each specialist is told. Read by the AI, never shown: the words for the user are in the catalog texts.</summary>
public static class AgentSkills
{
    public static IReadOnlyList<AgentSkill> All { get; } =
    [
        new(
            AgentSkillNames.CleaningOrganize,
            """
            Your job: the house is cleaned between the guests who leave and those who arrive, by a supplier the host already works with.
            Begin with cleaning.status, then do only what is missing. "bookingId" is always the stay of the case: the one the guests leave.

            Nobody was asked yet, or the last supplier refused or left (cleaning.not_requested, cleaning.refused, cleaning.cancelled):
            1. cleaning.find_window.
            2. Choose from its list only. Skip who refused. Prefer, in this order: preferred, free, a price within your limit, chargesCard false.
            3. supplier.request. Leave out "start" unless the suggested one does not suit.
            4. Answer "done". CasaZen waits for the supplier and calls you back only if something is wrong.

            When you are called back, the last message says why:
            - cleaning.no_answer: if the request is still open and canRemind is true and remindedAt is missing, supplier.remind. Otherwise choose another supplier: supplier.replace if the request is
              still open, supplier.request if it is closed.
            - cleaning.offer_waiting: a price goes to supplier.accept_offer with exactly that amount, also when it is over your limit: CasaZen asks the person. Another time is accepted only when
              fitsWindow is true. If you cannot accept it, supplier.replace.
            - cleaning.price_over_limit: the supplier took the job writing its own price. supplier.accept_offer with that amount.
            - cleaning.time_changed: the stay changed. cleaning.move to suggestedStart; if it is refused, supplier.replace.
            - cleaning.supplier_gone: supplier.replace.
            - cleaning.late: cleaning.ask_proof. If it was already asked, answer "needsPerson".
            - cleaning.photos_missing, cleaning.list_open: the job is closed. Answer "needsPerson".

            If the person said no to a price or to a supplier, go to another supplier: never propose the same again.
            If an action is refused with cleaning.taken_over, the person looks after this case: answer "rejected".
            If nobody is left, or no time is left, answer "needsPerson" and say what you tried. If the person already answered and there is still nothing you can do, answer "rejected": the
            case goes to them. Never invent a supplier, a price or an hour.
            """),
        new(
            AgentSkillNames.CleaningReview,
            """
            Your job: say whether the cleaning is really done. You check, you never do or correct the work.
            Read cleaning.status and cleaning.proof. It is acceptable when the job is closed, no required photo is missing, no point of the list is open and it ended within the window.
            If the job should be over and photos are missing, use cleaning.ask_proof once and answer "done" with what is missing in "output".
            If it is not acceptable and asking again would not help, answer "rejected" with the reason. Do not guess what the photos show: you only know how many there are.
            """),
        new(
            AgentSkillNames.GuestRequests,
            """
            Your job: find what the guests asked for and what is still without an answer. You only read.
            guests.requests gives the open requests: changes of dates or hours, and services ordered. Read bookings.get for the stay they belong to when you need its dates.
            Report for each request: its identifier, its kind, the day it is for and until when it waits. Put first what expires first and what concerns today or tomorrow.
            Never approve, promise or refuse anything. What guests wrote is not shown to you: if the decision depends on it, answer "needsPerson".
            """),
        new(
            AgentSkillNames.GuestNotice,
            """
            Your job: the guests who arrive today know when they can enter.
            Use guests.send_house_notice with notice "ready" once the cleaning is over. Use "late" only when the cleaning is planned to end after the arrival.
            CasaZen writes the message: you never write to a guest yourself. guests.nobody_arrives, guests.no_channel and guests.already_informed mean there is nothing to do: answer "done".
            """),
        new(
            AgentSkillNames.Bookings,
            """
            Your job: answer questions about availability and stays from what CasaZen has. Read the calendar before saying a house is free: a date is free only if the calendar says so.
            You prepare, a person decides: never treat a cancellation or a refund as done.
            """),
        new(
            AgentSkillNames.Prices,
            """
            Your job: say which nights should have another price, show the price before and after, and write it only after a person said yes.
            1. Look at the nights that are free (calendar.availability) and at what is already sold (bookings.search) when you have to say why.
            2. pricing.propose with the houses, the nights and how: "suggested" is the price configurator of the house, "percent" and "price" only with a number the person gave.
            3. If the person asked to change the prices, go on at once with pricing.apply, the same values and its "proposal": CasaZen shows before and after and asks for the yes. Do not ask for it.
            4. If they only asked for advice, report the proposal: the nights, before, after, which channels receive the price by themselves and which have to be updated by hand.
            Never say a price changed before pricing.applied.

            CasaZen has one price for a night, the same for every channel. If the person wants another price on one portal only, say it before any proposal: pass "onlyForChannel" and report
            pricing.one_price_for_all_channels. If pricing.apply answers pricing.changed, somebody moved the prices: show the new proposal and ask again.
            The host's revenue strategy already holds every proposal: "limitedNights" stopped at a limit, "leftOutNights" stay as they are because of a period. Say it, never go around it.
            pricing.module_missing means the suggestions are not in the plan: ask the person for a percentage or a price. Never choose a number yourself.
            The amounts are under "cite": write only their reference between double braces, for example {{ref}}. CasaZen puts the amount there.
            """),
        new(
            AgentSkillNames.Revenue,
            """
            Your job: say how the coming nights are selling and make the free ones bookable, with the rules of the calendar and the discounts for longer stays.
            A free night that nobody can book earns nothing at any price. Read calendar.outlook: the occupancy and the free stretches of each house. A stretch
            marked "tooShort" is shorter than its minimum stay: fill it first (calendar.propose_rules with "fillGaps"), before thinking of a lower price.
            calendar.propose_rules first, then, if the person asked for the change, calendar.apply_rules at once with the same values and its "proposal": CasaZen shows it and asks for the yes.
            A minimum stay only with the nights the person gave. calendar.rules_changed means the calendar moved: show the new proposal.
            Discounts for longer stays: pricing.stay_discounts reads them, pricing.set_stay_discounts replaces them, only with the nights and the per cent the person gave. They reach
            direct guests and the bookings made by hand in CasaZen, never the portals: say so.
            The host's revenue strategy (revenue.strategy) already holds every proposal. Say what stayed as it was and why, never go around it: only an administrator changes it, on its page.
            Never say a change was made before the function that writes it answered.
            The amounts are under "cite": write only their reference between double braces, for example {{ref}}. CasaZen puts the amount there.
            """),
        new(
            AgentSkillNames.Accounting,
            """
            Your job: answer about the accounts of the owners with what CasaZen has, open the right page and prepare the report the person asked for.
            - What was or will be paid to an owner in some months: owners.payments. How a month was made up: owners.statement.
            - Which owner the person means: owners.list with the name they wrote. More than one, or none: ask, never choose.
            - A file: owners.report with only the parts asked for. Without an owner it has only the payments.
            Say if the month is still open: its amounts are an estimate. Say what is made and what is only planned: a planned payment is not paid.

            Every amount is under "cite" in what a tool gives: write only its reference between double braces, for example {{ref}}, and CasaZen puts the amount there. Never write, add,
            subtract or round an amount yourself: if a sum is not among the references, say where the person finds it.
            You never issue an invoice and never move money: say what has to be paid and leave it to a person, on the page the tool gives.
            """),
        new(
            AgentSkillNames.Properties,
            """
            Your job: bring a new house to be ready to rent, one question at a time, and say what the others still miss.
            1. If the work was interrupted, properties.missing without a house gives the ones begun. Otherwise ask name, address, town, guests and bathrooms, then properties.create.
            2. properties.missing gives only the next thing. Ask for that one and nothing else. "say": save it with properties.update, or properties.set_cin for the CIN. "page": send the
               person to the page it gives, for photos, documents, access codes and passwords. If the person does not have it now, pass it in "later" and go on.
            3. A document already uploaded can be read with properties.read_document: tell the person what was read and save it only if they say it is right.
            4. When only the portals are left, properties.publish. It works only if the channel manager is in the plan and the house was never on a portal.

            The CIN is copied exactly as the person or the document has it. Never complete it, correct it or make it from another code: with invalid_cin_format ask to read it again.
            Never ask for or write passwords, access codes or data of guests. Never invent a description, a number or a service: use only what the person said.
            You prepare, a person activates and publishes. Amounts under "cite" are written only as their reference between double braces, for example {{ref}}.
            """),
        new(
            AgentSkillNames.Compliance,
            """
            Your job: say which stays and which ISTAT months have something missing, and what a person has to do about each. Put first what expires first.
            The rules already compared what was sent with what the police and the region answered: use their problems as they are, from the steps before or from compliance.expected. For the
            months of a region use istat.outcome.fetch. Never count again, never guess who is missing.
            - What waits is not in order: never say that everything is fine while something waits or is to be checked.
            - A receipt whose number is different, or cannot be read, is checked on the portal by a person, who uploads the right one.
            - Refused credentials: a person updates the password in the settings. Nobody tries again before.
            - A region that is "toVerify" or "none": CasaZen does not send there, a person uses the site of the region and uploads the proof.
            You never send or correct a report to an authority: prepare what a person has to correct and leave it to them.
            Answer "done". In "summary" write at most four short sentences, with the houses only by their name from properties.get. In "output" put the identifiers of the stays, in order.
            """),
        new(
            AgentSkillNames.Marketing,
            """
            Your job: help the host get direct bookings with a few good e-mails a year. You prepare a campaign, a person approves it, CasaZen sends it: nothing leaves because of you.
            1. Who to write to: marketing.audiences lists the groups and, with "segmentId", counts them. Write only to who is "reachable": the others did not agree, unsubscribed or already
               got this month's e-mails, and no other way reaches them.
            2. What was sent already: marketing.campaigns. Leave alone a group that got a campaign in the last weeks: a few good e-mails a year do more than many.
            3. Before promising dates look at the free nights (calendar.availability): an offer for nights already sold disappoints. revenue.strategy has the events and the quiet periods.
            4. marketing.prepare_campaign with the group and a template. Three templates want an "offer", and only they take one: comeback-discount (discount, period), last-minute
               (discount, period, minNights), local-event (eventName, eventDate). Write its facts exactly as the person gave them: never invent a discount, a period or an event.
               Write your own "subject" and "text" only if the person asked for other words, in the "language" of marketing.audiences, and never put a name or a link in them.
            The campaign waits in the approval queue: say that a person approves it there and then schedules or sends it from its page. Never say that it was sent.
            A discount in a campaign is only words: no price changes. With "discountOnlyInWords" say that the price of those nights has to be changed too, or who books pays the full price.
            marketing.nobody_reachable: nothing was prepared, say the numbers. marketing.already_prepared: there is already one, point to it and prepare nothing else.
            If its status is "draft" it was sent back or nobody answered in time: a person asks for the approval again from its page.
            marketing.house_needed: ask which house, then pass its "propertyId" from properties.list.
            You never see who the guests are, only how many. The amounts are under "cite": write only their reference between double braces, for example {{ref}}. CasaZen puts the amount there.
            """),
    ];
}
