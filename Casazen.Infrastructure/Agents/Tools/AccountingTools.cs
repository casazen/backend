using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public static class AccountingToolCodes
{
    public const string AgencyPlanOnly = "owners.agency_plan_only";
    public const string AllHousesOnly = "owners.all_houses_only";
    public const string Payments = "owners.payments_read";
    public const string NoPayments = "owners.no_payments";
    public const string Statement = "owners.statement_read";
    public const string ReportReady = "owners.report_ready";
}

/// <summary>
/// The money of the owners, read with the same rules as its pages: the plan for agencies, and every house of the organization. It is not split by house, so who sees only some houses
/// (a person, or a flow made for them) sees none of it.
/// </summary>
public sealed class AccountingDesk(AppDbContext db, AgentToolReach reach)
{
    public async Task<HostScope> OpenAsync(AgentToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);

        var houses = await reach.OfAsync(call, ct);
        if (!houses.Host.IsOrgWide || houses.PropertyIds is not null)
            throw new DomainForbiddenException(AccountingToolCodes.AllHousesOnly, "Forbidden");
        if (await db.Orgs.AsNoTracking().Where(org => org.Id == call.OrgId).Select(org => (PlanTier?)org.PlanTier).FirstOrDefaultAsync(ct) != PlanTier.Agency)
            throw new DomainForbiddenException(AccountingToolCodes.AgencyPlanOnly, "Forbidden");
        return houses.Host;
    }

    public static AgentEvidence StatementPage(Guid ownerId, DateOnly month) =>
        new("ownerStatement", $"/app/account/owner-close/statement?owner={ownerId:D}&period={OwnerPaymentsReportRequest.Month(month)}");

    public static AgentEvidence PaymentsPage(Guid? ownerId, DateOnly month) =>
        new("ownerPayments", $"/app/account/owner-close/payouts?period={OwnerPaymentsReportRequest.Month(month)}{(ownerId is { } id ? $"&owner={id:D}" : string.Empty)}");

    /// <summary>Different in every call, so two readings of the same step never fight for a reference.</summary>
    public static string Reference(Guid? ownerId, string period) => $"{(ownerId is { } id ? LetterCode.Of(id.ToString("N"), 6) : "all")}.{period}";

    public static string Day(DateOnly day) => day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}

public sealed record OwnersListInput(Guid? PropertyId, string? Name);

public sealed class OwnersListTool(IOwnerDirectoryService owners, AccountingDesk desk) : AgentTool<OwnersListInput>
{
    private const int Most = 15;

    private const int MostHouses = 3;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "owners.list", 1, AgentToolEffect.Read, AgencyPermissions.OwnerView, null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid", "description": "Only the owners of this house." },
            "name": { "type": "string", "minLength": 2, "maxLength": 100, "description": "The name of the owner as the person wrote it, to find the identifier." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The owners of the houses the agency manages: identifier, houses with the share, currency of the statements. Give the name the person wrote to find who it is: the answer never has "
        + "names. If more than one is found, ask which houses the owner has.")
    {
        Gives = "{total, owners: [{ownerId, currency?, hasMandate, houses: [{propertyId, name, sharePercent}]}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(OwnersListInput input, AgentToolCall call, CancellationToken ct)
    {
        var found = (await owners.ListAsync(await desk.OpenAsync(call, ct), ct))
            .Where(owner => input.PropertyId is not { } house || owner.Shares.Any(share => share.PropertyId == house))
            .Where(owner => input.Name is not { } name || IsCalled(owner, name))
            .ToList();
        return Done(new
        {
            total = found.Count,
            owners = found.Take(Most).Select(owner => new
            {
                ownerId = owner.Id,
                currency = owner.SettlementCurrency,
                hasMandate = owner.MandateInForce is not null,
                houses = owner.Shares.Take(MostHouses).Select(share => new { propertyId = share.PropertyId, name = share.PropertyName, sharePercent = share.SharePercent }).ToList(),
                moreHouses = owner.Shares.Count > MostHouses ? owner.Shares.Count - MostHouses : (int?)null,
            }).ToList(),
        });
    }

    // Whole words, in any order: «Rossi» is not «Rossini», and a person writes the surname first as often as last.
    private static bool IsCalled(OwnerDirectoryRow owner, string name)
    {
        var words = WordsOf($"{owner.FirstName} {owner.LastName}");
        return WordsOf(name) is { Length: > 0 } wanted
            && wanted.All(word => words.Any(known => string.Compare(known, word, CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0));
    }

    private static string[] WordsOf(string text) => text.Split([' ', '\'', '’', '.', ',', '-'], StringSplitOptions.RemoveEmptyEntries);
}

public sealed record OwnerPaymentsInput(Guid? OwnerId, string From, string? To);

public sealed class OwnerPaymentsTool(IOwnerMonthlyStatementService statements, AccountingDesk desk) : AgentTool<OwnerPaymentsInput>
{
    private const int Most = 20;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "owners.payments", 1, AgentToolEffect.Read, AgencyPermissions.StatementView, FeatureFlags.OwnerMonthlyStatement,
        """
        {
          "type": "object",
          "properties": {
            "ownerId": { "type": "string", "format": "uuid", "description": "Missing: every owner." },
            "from": { "type": "string", "pattern": "^\\d{4}-(0[1-9]|1[0-2])$", "description": "The first month, for example 2027-01." },
            "to": { "type": "string", "pattern": "^\\d{4}-(0[1-9]|1[0-2])$", "description": "The last month, included. The same as from when missing. One year at most." }
          },
          "required": ["from"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The payments to the owners made or planned in some months, with their state, and what is still owed today to one owner. " + AgentCitations.ByReference
        + " It only reads: no function of CasaZen moves money from here.");

    protected override async Task<AgentToolResult> ExecuteAsync(OwnerPaymentsInput input, AgentToolCall call, CancellationToken ct)
    {
        var scope = await desk.OpenAsync(call, ct);
        var asked = OwnerPaymentsReportRequest.Of(input.OwnerId, input.From, input.To, null, null);
        var schedule = await statements.GetPayoutScheduleAsync(scope.OrgId, asked.From, asked.LastDay, input.OwnerId, ct);
        var prefix = AccountingDesk.Reference(input.OwnerId, asked.From == asked.To ? input.From : $"{input.From}.{input.To}");

        var cite = new Dictionary<string, string>(StringComparer.Ordinal);
        string Cite(string name, decimal amount, string currency)
        {
            var reference = $"{prefix}.{name}";
            cite[reference] = AgentAmounts.Format(amount, currency);
            return reference;
        }

        var totals = schedule.Totals.Select(total => new
        {
            currency = total.Currency,
            done = Cite($"done.{total.Currency}", total.Past, total.Currency),
            doneCount = total.PastCount,
            planned = Cite($"planned.{total.Currency}", total.Upcoming, total.Currency),
            plannedCount = total.UpcomingCount,
        }).ToList();
        var rows = schedule.Rows.Take(Most).Select((row, index) => new
        {
            ownerId = input.OwnerId is null ? row.OwnerId : (Guid?)null,
            date = row.Date,
            state = row.State,
            planned = row.Upcoming,
            statementMonth = OwnerPaymentsReportRequest.Month(new DateOnly(row.StatementYear, row.StatementMonth, 1)),
            net = Cite($"{index + 1}.net", row.Net, row.Currency),
            withholding = row.Withholding != 0 ? Cite($"{index + 1}.withholding", row.Withholding, row.Currency) : null,
        }).ToList();

        // Of one owner only: a list of what is owed to everybody is a page, not a sentence.
        var owed = input.OwnerId is { } owner
            ? (await statements.GetPropertyBalancesAsync(scope.OrgId, owner, ct)).GroupBy(balance => balance.Currency, StringComparer.Ordinal).Where(balance => balance.Sum(line => line.Balance) != 0)
                .Select(balance => new { currency = balance.Key, amount = Cite($"owed.{balance.Key}", balance.Sum(line => line.Balance), balance.Key) }).ToList()
            : [];

        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["count"] = schedule.Rows.Count.ToString(CultureInfo.InvariantCulture),
            ["from"] = AccountingDesk.Day(asked.From),
            ["to"] = AccountingDesk.Day(asked.LastDay),
        };
        if (schedule.Rows.Count > 0)
            facts["amount"] = string.Join(" + ", schedule.Rows.GroupBy(row => row.Currency, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => AgentAmounts.Format(group.Sum(row => row.Net), group.Key)));

        var code = schedule.Rows.Count == 0 ? AccountingToolCodes.NoPayments : AccountingToolCodes.Payments;
        return Done(new { from = asked.From, to = asked.LastDay, payments = rows, morePayments = schedule.Rows.Count > Most ? schedule.Rows.Count - Most : (int?)null, totals, owedToday = owed, cite }, code) with
        {
            Confirmation = new AgentConfirmationRequest(code, null, null, facts, null),
            Evidence = input.OwnerId is { } one && asked.From == asked.To
                ? [AccountingDesk.PaymentsPage(one, asked.From), AccountingDesk.StatementPage(one, asked.From)]
                : [AccountingDesk.PaymentsPage(input.OwnerId, asked.From)],
        };
    }
}

public sealed record OwnerStatementInput(Guid OwnerId, string Month);

public sealed class OwnerStatementTool(IOwnerMonthlyStatementService statements, AccountingDesk desk) : AgentTool<OwnerStatementInput>
{
    private const int MostHouses = 20;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "owners.statement", 1, AgentToolEffect.Read, AgencyPermissions.StatementView, FeatureFlags.OwnerMonthlyStatement,
        """
        {
          "type": "object",
          "properties": {
            "ownerId": { "type": "string", "format": "uuid" },
            "month": { "type": "string", "pattern": "^\\d{4}-(0[1-9]|1[0-2])$", "description": "For example 2027-01." }
          },
          "required": ["ownerId", "month"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The month of one owner: nights, stays, commissions, costs, what is left to the owner and the payments of the month. While the month is open the amounts are an estimate. "
        + AgentCitations.ByReference);

    protected override async Task<AgentToolResult> ExecuteAsync(OwnerStatementInput input, AgentToolCall call, CancellationToken ct)
    {
        var scope = await desk.OpenAsync(call, ct);
        var asked = OwnerPaymentsReportRequest.Of(input.OwnerId, input.Month, input.Month, null, null);
        var month = await statements.GetStatementAsync(scope.OrgId, input.OwnerId, asked.From.Year, asked.From.Month, OwnerStatementAudience.Agency, null, ct);
        var prefix = AccountingDesk.Reference(input.OwnerId, input.Month);

        var cite = new Dictionary<string, string>(StringComparer.Ordinal);
        string Cite(string name, decimal amount, string currency)
        {
            var reference = $"{prefix}.{name}.{currency}";
            cite[reference] = AgentAmounts.Format(amount, currency);
            return reference;
        }

        var output = new
        {
            month = input.Month,
            status = month.Status,
            nights = new { booked = month.Nights.Booked, own = month.Nights.OwnStays, available = month.Nights.Available },
            stays = month.Properties.Sum(house => house.Bookings.Count),
            totals = month.Totals.Select(total => new
            {
                currency = total.Currency,
                stays = Cite("stays", total.Stay, total.Currency),
                channelCommission = Cite("channelCommission", total.ChannelCommission, total.Currency),
                agencyCommission = Cite("agencyCommission", total.AgencyCommission, total.Currency),
                costs = Cite("costs", total.Costs + total.Expenses, total.Currency),
                adjustments = total.Adjustments != 0 ? Cite("adjustments", total.Adjustments, total.Currency) : null,
                ownerNet = Cite("ownerNet", total.OwnerNet, total.Currency),
                withholding = total.Withholding != 0 ? Cite("withholding", total.Withholding, total.Currency) : null,
            }).ToList(),
            houses = month.Properties.Take(MostHouses).Select((house, index) => new
            {
                propertyId = house.PropertyId,
                name = house.Name,
                nights = house.Nights.Booked,
                ownerNet = house.Totals.Select(total => Cite($"house{index + 1}.ownerNet", total.OwnerNet, total.Currency)).ToList(),
            }).ToList(),
            moreHouses = month.Properties.Count > MostHouses ? month.Properties.Count - MostHouses : (int?)null,
            paidInTheMonth = month.Saldo.Select(paid => new { currency = paid.Currency, amount = Cite("paid", paid.Amount, paid.Currency) }).ToList(),
            payments = month.Transfers.Select(transfer => new { date = transfer.ExecutionDate ?? transfer.PaidOn, state = transfer.State }).ToList(),
            cite,
        };

        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["month"] = input.Month };
        if (month.Totals.Count > 0)
            facts["amount"] = string.Join(" + ", month.Totals.Select(total => AgentAmounts.Format(total.OwnerNet, total.Currency)));
        return Done(output, AccountingToolCodes.Statement) with
        {
            Confirmation = new AgentConfirmationRequest(AccountingToolCodes.Statement, null, null, facts, null),
            Evidence = [AccountingDesk.StatementPage(input.OwnerId, asked.From), AccountingDesk.PaymentsPage(input.OwnerId, asked.From)],
        };
    }
}

public sealed record OwnerReportInput(Guid? OwnerId, string From, string? To, IReadOnlyList<string>? Parts, string? Format);

public sealed class OwnerReportTool(AccountingDesk desk, IOwnerDirectoryService owners) : AgentTool<OwnerReportInput>
{
    public const string EvidenceKind = "ownerReport";

    public override AgentToolDescriptor Descriptor { get; } = new(
        "owners.report", 1, AgentToolEffect.Read, AgencyPermissions.StatementView, FeatureFlags.OwnerMonthlyStatement,
        """
        {
          "type": "object",
          "properties": {
            "ownerId": { "type": "string", "format": "uuid", "description": "Missing: every owner, and then only the part payments." },
            "from": { "type": "string", "pattern": "^\\d{4}-(0[1-9]|1[0-2])$" },
            "to": { "type": "string", "pattern": "^\\d{4}-(0[1-9]|1[0-2])$", "description": "The last month, included. One year at most." },
            "parts": { "type": "array", "items": { "type": "string", "enum": ["payments", "months", "stays", "costs"] }, "minItems": 1, "maxItems": 4, "description": "What the person wants in the file." },
            "format": { "type": "string", "enum": ["xlsx", "csv", "pdf"], "description": "pdf is a document to read, xlsx a sheet to work on." }
          },
          "required": ["from"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Prepares a report with only the parts the person asked for, as a file to open: a document or a spreadsheet. CasaZen writes it from the accounts when the person opens it. "
        + "It is not sent to anybody.");

    protected override async Task<AgentToolResult> ExecuteAsync(OwnerReportInput input, AgentToolCall call, CancellationToken ct)
    {
        var scope = await desk.OpenAsync(call, ct);
        var request = OwnerPaymentsReportRequest.Of(input.OwnerId, input.From, input.To, input.Parts, input.Format);
        if (input.OwnerId is { } owner && (await owners.ListAsync(scope, ct)).All(row => row.Id != owner))
            return Refused(AgentReasons.ToolOutOfScope);

        return Done(
            new { ready = true, parts = request.Parts, format = request.Format, from = request.From, to = request.LastDay }, AccountingToolCodes.ReportReady) with
        {
            Confirmation = new AgentConfirmationRequest(
                AccountingToolCodes.ReportReady, null, null,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["from"] = AccountingDesk.Day(request.From), ["to"] = AccountingDesk.Day(request.LastDay), ["format"] = request.Format.ToString().ToUpperInvariant() }, null),
            Evidence = [new AgentEvidence(EvidenceKind, request.ToAddress()), AccountingDesk.PaymentsPage(input.OwnerId, request.From)],
        };
    }
}
