using System.Globalization;
using System.Text;
using Casazen.Core.Authorization;
using Casazen.Core.Features;

namespace Casazen.Core.Agents;

/// <summary>
/// A page of the app a request can lead to. <paramref name="Meaning"/> is for the AI, which only names the page and gives the values: the address is built here, so no address written
/// by a model ever reaches the browser.
/// </summary>
public sealed record AgentPage(string Key, string Path, string Meaning, IReadOnlyList<string> Permissions)
{
    /// <summary>One of these has to be on. None means that the page is always there.</summary>
    public IReadOnlyList<string> AnyFlag { get; init; } = [];

    public bool AdministratorsOnly { get; init; }

    public IReadOnlyList<AgentPageFilter> Filters { get; init; } = [];
}

/// <summary><paramref name="Parameter"/> is the name in the address, or <c>{id}</c> when the value is a part of the path: then the page cannot be opened without it.</summary>
public sealed record AgentPageFilter(string Name, AgentPageFilterKind Kind, string Parameter)
{
    public const string InPath = "{id}";

    public IReadOnlyList<string> Values { get; init; } = [];
}

public enum AgentPageFilterKind
{
    House,
    Booking,
    Supplier,
    Owner,
    Day,

    /// <summary>Two days joined by «..»; one of the two may be missing.</summary>
    Days,
    Month,
    Choice,
    Text,
}

public static class AgentPages
{
    private const string PropertyRead = "property.read";
    private const string PropertyWrite = "property.write";
    private const string BookingRead = "booking.read";
    private const string BookingWrite = "booking.write";
    private const string PaymentRead = "payment.read";
    private const string PaymentWrite = "payment.write";
    private const string Root = "/app/short-rent";

    private static readonly AgentPageFilter House = new("house", AgentPageFilterKind.House, "propertyId");

    /// <summary>Where the person chooses between two memories that say the opposite.</summary>
    public const string Memory = $"{Root}/settings/agents?tab=memory";

    public const string Calendar = "calendar";

    public const string HouseDiscounts = "house_discounts";

    public static IReadOnlyList<AgentPage> All { get; } =
    [
        new("dashboard", Root, "the overview of today: arrivals, departures, what waits", [PropertyRead]) { Filters = [House] },
        new("houses", $"{Root}/properties", "the list of the houses", [PropertyRead]),
        new("house_new", $"{Root}/properties/create", "the guided procedure to add a house, with its photos and documents", [PropertyWrite]),
        new("house", $"{Root}/properties/{{id}}", "one house: data, photos, rules, documents", [PropertyRead]) { Filters = [new("house", AgentPageFilterKind.House, AgentPageFilter.InPath)] },
        new("house_prices", $"{Root}/properties/{{id}}/pricing", "the prices and the seasons of one house", [PropertyRead])
        {
            Filters = [new("house", AgentPageFilterKind.House, AgentPageFilter.InPath)],
        },
        new(HouseDiscounts, $"{Root}/properties/create?propertyId={{id}}&step=prices", "the discounts for longer stays of one house", [PropertyWrite])
        {
            Filters = [new("house", AgentPageFilterKind.House, AgentPageFilter.InPath)],
        },
        new("bookings", $"{Root}/bookings", "the list of the bookings, which can be filtered and downloaded as a CSV file", [BookingRead])
        {
            Filters =
            [
                new("house", AgentPageFilterKind.House, "f_property"),
                new("arrival", AgentPageFilterKind.Days, "f_arrival"),
                new("state", AgentPageFilterKind.Choice, "chip") { Values = ["all", "upcoming", "inProgress", "toConfirm", "completed", "cancelled"] },
                new("checkin", AgentPageFilterKind.Choice, "f_checkin") { Values = ["done", "waiting", "toSend"] },
                new("text", AgentPageFilterKind.Text, "q"),
            ],
        },
        new("booking_new", $"{Root}/bookings/create", "the form to write a booking by hand", [BookingWrite]) { Filters = [House] },
        new("booking", $"{Root}/bookings/{{id}}", "one booking with its guest, payments and messages", [BookingRead])
        {
            Filters = [new("booking", AgentPageFilterKind.Booking, AgentPageFilter.InPath)],
        },
        new("booking_dates", $"{Root}/bookings/{{id}}/edit", "the change of the dates, the guests or the price of one booking", [BookingWrite])
        {
            Filters =
            [
                new("booking", AgentPageFilterKind.Booking, AgentPageFilter.InPath),
                new("arrival", AgentPageFilterKind.Day, "checkIn"),
                new("departure", AgentPageFilterKind.Day, "checkOut"),
            ],
        },
        new(Calendar, $"{Root}/bookings/calendar", "the calendar of all the houses, free and taken nights", [BookingRead])
        {
            Filters = [House, new("from", AgentPageFilterKind.Day, "from")],
        },
        new("calendar_changes", $"{Root}/bookings/calendar/bulk", "changing prices, minimum nights or closed nights on many days or houses at once", [PropertyWrite]),
        new("payments", $"{Root}/payments", "the payments of the guests", [PaymentRead])
        {
            Filters =
            [
                new("state", AgentPageFilterKind.Choice, "chip") { Values = ["toCollect", "collected", "refunded"] },
                new("days", AgentPageFilterKind.Days, "f_date"),
            ],
        },
        new("payment_new", $"{Root}/payments/create", "writing down a payment received from a guest", [PaymentWrite])
        {
            Filters = [new("booking", AgentPageFilterKind.Booking, "bookingId")],
        },
        new("guest_invoices", $"{Root}/fiscal/documents", "the receipts and the invoices given to the guests", [PropertyRead, PaymentRead])
        {
            AnyFlag = [FeatureFlags.FiscalDocumentIssuance, FeatureFlags.OctorateDocumentImport],
            Filters =
            [
                new("from", AgentPageFilterKind.Day, "from"),
                new("to", AgentPageFilterKind.Day, "to"),
                new("booking", AgentPageFilterKind.Booking, "bookingId"),
            ],
        },
        new("jobs", $"{Root}/interventions", "the jobs asked to the suppliers, cleanings included, with their state and payment", [PropertyRead])
        {
            Filters =
            [
                new("house", AgentPageFilterKind.House, "f_property"),
                new("supplier", AgentPageFilterKind.Supplier, "f_supplier"),
                new("days", AgentPageFilterKind.Days, "f_date"),
            ],
        },
        new("job_new", $"{Root}/interventions/request", "asking a supplier for a job", [HostPermissions.ServiceRequestWrite])
        {
            Filters = [House, new("booking", AgentPageFilterKind.Booking, "bookingId"), new("day", AgentPageFilterKind.Day, "date")],
        },
        new("suppliers", $"{Root}/marketplace", "finding and choosing suppliers", [BookingRead]),
        new("alloggiati", $"{Root}/alloggiati", "the guests to send to Alloggiati Web, the portal of the police", [BookingRead]),
        new("alloggiati_receipts", $"{Root}/alloggiati/reports", "what was sent to Alloggiati Web, with the receipts", [BookingRead]),
        new("compliance", $"{Root}/compliance", "the legal duties of each house and what is missing", [PropertyRead]),
        new("istat", $"{Root}/compliance/istat", "the monthly data on the arrivals for the statistics of the region (ISTAT)", [BookingRead])
        {
            Filters = [new("month", AgentPageFilterKind.Month, "period"), new("house", AgentPageFilterKind.House, "property")],
        },
        new("tourist_tax", $"{Root}/reports/tourist-tax", "the tourist tax collected and to pay", [PaymentRead]),
        new("reports", $"{Root}/reports", "income, costs and results", [PaymentRead]),
        new("occupancy", $"{Root}/reports/occupancy", "how many nights are taken, by house and by month", [BookingRead])
        {
            AnyFlag = [FeatureFlags.ReportsSuite],
        },
        new("messages", $"{Root}/messages", "the messages with the guests", [BookingRead]),
        new("guest_requests", $"{Root}/guest-requests", "what the guests asked for: extras, changes, early arrivals", [BookingWrite]) { AnyFlag = [FeatureFlags.GuestExtraRequestInbox] },
        new("guests", $"{Root}/guests", "the guests, past and present", [BookingRead]),
        new("reviews", $"{Root}/reviews", "the reviews", [BookingRead]),
        new("tasks", $"{Root}/activities", "the to-do list of the team", [PropertyRead])
        {
            Filters = [new("from", AgentPageFilterKind.Day, "from"), new("to", AgentPageFilterKind.Day, "to")],
        },
        new("check_ins", $"{Root}/check-ins", "the online check-ins and what each guest still has to do", [BookingRead]) { AnyFlag = [FeatureFlags.CheckinQueue] },
        new("identity_checks", $"{Root}/verifications", "the identity documents a person has to look at", [HostPermissions.VerificationDecision]),
        new("house_guide", $"{Root}/settings/house-guide", "the guide of the house the guests read", [HostPermissions.GuestPortalManage, PropertyRead])
        {
            AnyFlag = [FeatureFlags.GuestPortal],
            AdministratorsOnly = true,
            Filters = [House],
        },
        new("automations", $"{Root}/settings/agents", "the flows, what they did and their rules", [HostPermissions.AgentsRead]),
        new("agent_settings", $"{Root}/settings/agents?tab=rules", "the limits, the confirmed addresses of other services and the AI credit of the flows", [HostPermissions.AgentsRead])
        {
            AdministratorsOnly = true,
        },
        new("owner_month", "/app/account/owner-close", "the month of a house owner: income, costs, statement and what to pay the owner", [AgencyPermissions.StatementView])
        {
            AnyFlag = [FeatureFlags.AgencyTier],
            AdministratorsOnly = true,
            Filters = [new("month", AgentPageFilterKind.Month, "period"), new("owner", AgentPageFilterKind.Owner, "owner")],
        },
        new("owners", "/app/account/owners", "the owners of the houses", [AgencyPermissions.OwnerView]) { AnyFlag = [FeatureFlags.AgencyTier], AdministratorsOnly = true },
        new("revenue_strategy", "/app/settings/bookings/revenue-strategy", "the limits and the periods the agents keep to on prices and minimum stays: events, floor and ceiling, largest discount", [PropertyWrite])
        {
            AnyFlag = [FeatureFlags.RevenueStrategy],
            AdministratorsOnly = true,
        },
        new("team_invite", "/app/account/people/invite", "inviting a colleague", [AccountContext.Permissions.MembersManage]),
        new("campaigns", $"{Root}/crm/campaigns", "the e-mail campaigns to the guests, with their results", [HostPermissions.Marketing])
        {
            AnyFlag = [FeatureFlags.CrmMarketing],
        },
        new("guest_groups", $"{Root}/crm/segments", "the groups of guests a campaign can be sent to", [HostPermissions.Marketing])
        {
            AnyFlag = [FeatureFlags.CrmMarketing],
        },
        new("email_templates", $"{Root}/crm/templates", "the e-mail templates of the campaigns", [HostPermissions.Marketing]) { AnyFlag = [FeatureFlags.MarketingEmailTemplates] },
        new("social_posts", $"{Root}/crm/social", "the posts for Facebook and Instagram", [HostPermissions.Marketing]) { AnyFlag = [FeatureFlags.MarketingSocialHub] },
        // The queue opens with either permission and shows each its own items: one page for who decides on the messages and the actions, one for who decides on the campaigns.
        new("approvals", $"{Root}/approval-queue", "messages, replies to reviews and actions of the flows that wait for a yes", [HostPermissions.ApprovalDecide]),
        new("campaign_approvals", $"{Root}/approval-queue", "the campaigns that wait for a yes", [HostPermissions.Marketing]) { AnyFlag = [FeatureFlags.CrmMarketing] },
        new("consents", $"{Root}/crm/consents", "which guests agreed to get offers", ["guest.read"]) { AnyFlag = [FeatureFlags.CrmMarketing] },
        new("marketing_settings", $"{Root}/settings/marketing", "the sender, the look and the newsletter of the campaigns", [HostPermissions.Marketing])
        {
            AnyFlag = [FeatureFlags.CrmMarketing],
            AdministratorsOnly = true,
        },
    ];

    public static AgentPage? Find(string? key) => All.FirstOrDefault(page => string.Equals(page.Key, key, StringComparison.Ordinal));

    /// <summary>The address with the values that are right for their filter. <c>null</c> when the page needs one it does not have.</summary>
    /// <param name="values">By the name of the filter: identifiers already resolved, days as <c>yyyy-MM-dd</c>, months as <c>yyyy-MM</c>.</param>
    public static string? UrlOf(AgentPage page, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(values);

        var url = new StringBuilder(page.Path);
        var separator = page.Path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        foreach (var filter in page.Filters)
        {
            var value = values.TryGetValue(filter.Name, out var given) ? given.Trim() : string.Empty;
            var right = IsRight(filter, value);
            if (filter.Parameter == AgentPageFilter.InPath)
            {
                if (!right)
                    return null;
                url.Replace(AgentPageFilter.InPath, Uri.EscapeDataString(value));
            }
            else if (right)
            {
                url.Append(separator).Append(filter.Parameter).Append('=').Append(Uri.EscapeDataString(value));
                separator = '&';
            }
        }

        return url.ToString();
    }

    public static bool IsRight(AgentPageFilter filter, string value)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(value);

        return filter.Kind switch
        {
            AgentPageFilterKind.House or AgentPageFilterKind.Booking or AgentPageFilterKind.Supplier or AgentPageFilterKind.Owner => Guid.TryParseExact(value, "D", out _),
            AgentPageFilterKind.Day => IsDay(value),
            AgentPageFilterKind.Days => value.Split("..") is [var from, var to] && (from.Length > 0 || to.Length > 0) && (from.Length == 0 || IsDay(from)) && (to.Length == 0 || IsDay(to))
                                        && (from.Length == 0 || to.Length == 0 || string.CompareOrdinal(from, to) <= 0),
            AgentPageFilterKind.Month => DateOnly.TryParseExact($"{value}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            AgentPageFilterKind.Choice => filter.Values.Contains(value, StringComparer.Ordinal),
            _ => value.Length is > 0 and <= 80,
        };
    }

    private static bool IsDay(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
