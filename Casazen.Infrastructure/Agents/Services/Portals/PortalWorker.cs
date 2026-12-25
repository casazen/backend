using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Portals;

public sealed class PortalWorker(
    IServiceScopeFactory scopes,
    IPortalCatalog catalog,
    PortalStore store,
    PortalSignIn signIn,
    PortalProcedure procedure,
    PortalReceipts receipts,
    IFeatureFlags featureFlags,
    ILogger<PortalWorker> logger) : IPortalWork
{
    private const int MaxRows = 200;

    private const string Done = "done";

    private const string Missing = "missing";

    public async Task<PortalOutcome> PreviewAsync(PortalJob job, CancellationToken ct)
    {
        var (plan, stopped) = await PlanAsync(job, ct);
        return plan is null ? stopped! : About(plan, new PortalOutcome(true, PortalReasons.Simulated));
    }

    public async Task<PortalOutcome> DoAsync(PortalJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var trace = PortalTrace.Start(PortalTrace.Work, job.OrgId, job.RunId);
        var card = catalog.Find(job.PortalKey);
        var outcome = await WorkAsync(job, trace.On(card, card?.Operation(job.Operation)), ct);
        trace.End(outcome.ReasonCode);
        return outcome;
    }

    private async Task<PortalOutcome> WorkAsync(PortalJob job, PortalTrace trace, CancellationToken ct)
    {
        var (plan, stopped) = await PlanAsync(job, ct);
        if (plan is null)
            return stopped!;

        trace.On(plan.Card, plan.Operation);

        await using var turn = await store.TakeTurnAsync(job.OrgId, plan.Connection.Id, ct);
        if (turn is null)
            return About(plan, new PortalOutcome(false, PortalReasons.Busy));

        // Read again under the turn: the one before may have signed in, or have been refused.
        if (await store.FindAsync(job.OrgId, plan.Connection.Id, ct) is not { } connection)
            return new PortalOutcome(false, PortalReasons.NotConnected);
        plan = plan with { Connection = connection };
        var entry = await signIn.EnterAsync(connection, plan.Card, job.RunId, ct);
        if (entry.Visit is not { } visit)
            return About(plan, new PortalOutcome(false, entry.ReasonCode));

        try
        {
            var outcome = await RunAsync(visit, plan, job.RunId, ct);
            if (outcome.Ok)
                await FinishAsync(visit, plan, ct);
            return About(plan, outcome);
        }
        finally
        {
            trace.Acted(visit.Actions);
            await signIn.LeaveAsync(visit, connection);
        }
    }

    /// <summary>What a connection can do, looked at without sending anything: for a submit only its proof is read.</summary>
    internal async Task<PortalOperationCheck> TryAsync(PortalVisit visit, PortalConnection connection, PortalOperation operation, IReadOnlyList<PortalHouse> houses, CancellationToken ct)
    {
        var period = operation.Period == PortalPeriodKind.None ? null : PortalPeriod.Last(operation.Period, store.Today);
        // What the flow gives is not here yet: an operation that needs it is tried at its first use.
        if (operation.Inputs.Count > 0 && operation.Kind == PortalOperationKind.Read)
            return new PortalOperationCheck(operation.Key, period?.ToString(), true, null);

        var values = ValuesOf(period, operation.PerHouse ? houses.FirstOrDefault() : null, new Dictionary<string, string>());
        if (operation.PerHouse && houses.Count == 0)
            return new PortalOperationCheck(operation.Key, period?.ToString(), false, PortalReasons.InputMissing);

        var result = operation.Kind == PortalOperationKind.Read
            ? await procedure.RunAsync(visit, operation.Steps, values, ct)
            : new PortalStepsResult((await LookAsync(visit, operation, values, ct)).Problem, [], []);
        await store.LogAsync(connection, PortalAccessLogKind.Read, result.Problem is null ? PortalAccessOutcome.Ok : PortalAccessOutcome.Failed, result.Problem ?? PortalReasons.ReadDone, null, null, ct);
        return new PortalOperationCheck(operation.Key, period?.ToString(), result.Problem is null, result.Problem);
    }

    internal async Task<IReadOnlyList<PortalHouse>> HousesOfAsync(PortalConnection connection, PortalCard card, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(connection.OrgId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var query = db.Properties.AsNoTracking().Where(property => property.OrgId == connection.OrgId && property.IsActive);
        if (connection.PropertyIds is { } chosen)
            query = query.Where(property => chosen.Contains(property.Id));
        else
            query = query.InRegionsOf(card);
        return await query.OrderBy(property => property.Name).Select(property => new PortalHouse(property.Id, property.Name, property.CinCode, property.RegionalCode)).ToListAsync(ct);
    }

    private async Task<(PortalPlan? Plan, PortalOutcome? Stopped)> PlanAsync(PortalJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!featureFlags.IsOn(FeatureFlags.AgentBrowser))
            return (null, Stop(AgentReasons.ToolDisabled));

        var known = (await store.ListAsync(job.OrgId, ct))
            .Where(row => row.Status != PortalConnectionStatus.Revoked && (job.ConnectionId is null || row.Id == job.ConnectionId) && (job.PortalKey is null || row.PortalKey == job.PortalKey))
            .ToList();
        var key = job.PortalKey ?? known.FirstOrDefault()?.PortalKey;
        if (catalog.Find(key) is not { } card)
            return (null, Stop(key is null ? PortalReasons.NotConnected : PortalReasons.PortalUnknown));
        if (!catalog.IsUsable(card))
            return (null, Stop(PortalReasons.NotVerified));
        if (card.Operation(job.Operation) is not { } operation || operation.Kind != job.Kind)
            return (null, Stop(PortalReasons.OperationUnknown));

        // The one that is ready first, then the one a person has to put right: its reason is what the flow says.
        PortalOutcome? stopped = null;
        foreach (var connection in known.OrderBy(row => row.Status switch { PortalConnectionStatus.Connected => 0, PortalConnectionStatus.Blocked => 1, _ => 2 }))
        {
            var houses = await HousesOfAsync(connection, card, ct);
            if (job.PropertyIds is { } asked)
            {
                if (asked.Any(id => houses.All(house => house.Id != id)))
                    continue;
                houses = [.. houses.Where(house => asked.Contains(house.Id))];
            }

            if (job.ReachablePropertyIds is { } reachable)
            {
                // An operation on the whole account speaks of all its houses: who reaches only some cannot ask for it.
                if (!operation.PerHouse && houses.Any(house => !reachable.Contains(house.Id)))
                {
                    stopped ??= Stop(AgentReasons.ToolOutOfScope);
                    continue;
                }

                houses = [.. houses.Where(house => reachable.Contains(house.Id))];
            }

            if (connection.Status != PortalConnectionStatus.Connected)
            {
                stopped ??= connection.Status == PortalConnectionStatus.Blocked ? Refused(connection, houses) : Stop(PortalReasons.NotConnected);
                continue;
            }

            if (!connection.AllowedOperations.Contains(operation.Key, StringComparer.Ordinal))
            {
                stopped ??= Stop(PortalReasons.OperationNotAllowed);
                continue;
            }

            return Complete(job, connection, card, operation, houses);
        }

        return (null, stopped ?? Stop(PortalReasons.NotConnected));

        // Says which connection it is: the flow asks the person for the new password and goes on by itself.
        PortalOutcome Refused(PortalConnection connection, IReadOnlyList<PortalHouse> houses)
        {
            var (plan, missing) = Complete(job, connection, card, operation, houses);
            return plan is null ? missing! : About(plan, Stop(connection.LastErrorCode ?? PortalReasons.PasswordRejected));
        }
    }

    private (PortalPlan? Plan, PortalOutcome? Stopped) Complete(PortalJob job, PortalConnection connection, PortalCard card, PortalOperation operation, IReadOnlyList<PortalHouse> houses)
    {
        PortalPeriod? period = null;
        if (operation.Period != PortalPeriodKind.None)
        {
            period = job.Period is null ? PortalPeriod.Last(operation.Period, store.Today) : PortalPeriod.Parse(operation.Period, job.Period);
            if (period is null)
                return (null, Stop(PortalReasons.InputMissing));
        }

        if (operation.PerHouse && houses.Count == 0)
            return (null, Stop(PortalReasons.InputMissing));
        return operation.Inputs.All(input => job.Values.TryGetValue(input.Key, out var value) && IsValid(input.Value, value)) && job.Values.Keys.All(operation.Inputs.ContainsKey)
            ? (new PortalPlan(connection, card, operation, period, houses, job.Values), null)
            : (null, Stop(PortalReasons.InputMissing));
    }

    private static PortalOutcome Stop(string reasonCode) => new(false, reasonCode);

    private static bool IsValid(PortalInput input, string value) => value.Length > 0 && value.Length <= input.MaxLength && !value.Any(char.IsControl) && input.Type switch
    {
        "number" => decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _),
        "date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        _ => true,
    };

    private async Task<PortalOutcome> RunAsync(PortalVisit visit, PortalPlan plan, Guid? runId, CancellationToken ct)
    {
        var readings = new List<PortalReading>();
        var kept = new List<string>();
        var sent = 0;
        IReadOnlyList<PortalHouse?> turns = plan.Operation.PerHouse ? plan.Houses : [null];
        foreach (var house in turns)
        {
            var (reason, steps) = await OnceAsync(visit, plan, ValuesOf(plan.Period, house, plan.Values), runId, ct);
            readings.AddRange(steps.Readings.Select(reading => new PortalReading(
                reading.Name, house?.Id, reading.Text is null ? null : PortalPageRepair.WithoutPeople(reading.Text),
                reading.Rows?.Take(MaxRows).Select(row => (IReadOnlyList<string>)[.. row.Select(PortalPageRepair.WithoutPeople)]).ToList())));
            foreach (var file in steps.Files)
            {
                kept.Add(await receipts.KeepAsync(plan.Connection, file, ct));
                await store.LogAsync(plan.Connection, PortalAccessLogKind.Download, PortalAccessOutcome.Ok, PortalReasons.ReadDone, runId, null, ct);
            }

            if (reason is not (PortalReasons.ReadDone or PortalReasons.Submitted or PortalReasons.AlreadyDone))
                return new PortalOutcome(false, reason) { Readings = readings, Receipts = kept };
            sent += reason == PortalReasons.Submitted ? 1 : 0;
        }

        return new PortalOutcome(true, plan.Operation.Kind == PortalOperationKind.Read ? PortalReasons.ReadDone : sent > 0 ? PortalReasons.Submitted : PortalReasons.AlreadyDone)
        {
            Readings = readings,
            Receipts = kept,
        };
    }

    private async Task<(string Reason, PortalStepsResult Steps)> OnceAsync(PortalVisit visit, PortalPlan plan, PortalValues values, Guid? runId, CancellationToken ct)
    {
        try
        {
            return plan.Operation.Kind == PortalOperationKind.Read ? await ReadAsync(visit, plan, values, runId, ct) : await SubmitAsync(visit, plan, values, runId, ct);
        }
        catch (PortalInputMissingException missing)
        {
            logger.LogWarning("Portal {Portal}: {Operation} needs {Value} for connection {ConnectionId} and nobody wrote it", plan.Card.Key, plan.Operation.Key, missing.Name, plan.Connection.Id);
            return (PortalReasons.InputMissing, new PortalStepsResult(PortalReasons.InputMissing, [], []));
        }
    }

    private async Task<(string Reason, PortalStepsResult Steps)> ReadAsync(PortalVisit visit, PortalPlan plan, PortalValues values, Guid? runId, CancellationToken ct)
    {
        var steps = await procedure.RunAsync(visit, plan.Operation.Steps, values, ct);
        await store.LogAsync(plan.Connection, PortalAccessLogKind.Read, OutcomeOf(steps.Problem), steps.Problem ?? PortalReasons.ReadDone, runId, null, ct);
        return (steps.Problem ?? PortalReasons.ReadDone, steps);
    }

    // Looks before and after. What is already there is not sent again, and only what the site shows counts as sent.
    private async Task<(string Reason, PortalStepsResult Steps)> SubmitAsync(PortalVisit visit, PortalPlan plan, PortalValues values, Guid? runId, CancellationToken ct)
    {
        var nothing = new PortalStepsResult(null, [], []);
        var before = await LookAsync(visit, plan.Operation, values, ct);
        if (before.Problem is not null)
            return await LoggedAsync(before.Problem, nothing);
        if (before.IsDone)
            return await LoggedAsync(PortalReasons.AlreadyDone, await ReceiptAsync(visit, plan.Operation, values, ct));

        var steps = await procedure.RunAsync(visit, plan.Operation.Steps, values, ct, plan.Operation.Rejected);
        if (steps.Problem is { } problem)
            return await LoggedAsync(problem, steps);

        var after = await LookAsync(visit, plan.Operation, values, ct);
        if (after.IsDone)
            return await LoggedAsync(PortalReasons.Submitted, await ReceiptAsync(visit, plan.Operation, values, ct));

        logger.LogWarning("Portal {Portal}: {Operation} was sent for connection {ConnectionId} and the site does not show it", plan.Card.Key, plan.Operation.Key, plan.Connection.Id);
        return await LoggedAsync(PortalReasons.SubmitUncertain, steps);

        async Task<(string, PortalStepsResult)> LoggedAsync(string reason, PortalStepsResult result)
        {
            var outcome = reason is PortalReasons.Submitted or PortalReasons.AlreadyDone ? PortalAccessOutcome.Ok : reason == PortalReasons.SubmitRejected ? PortalAccessOutcome.Rejected : OutcomeOf(reason);
            await store.LogAsync(plan.Connection, PortalAccessLogKind.Submit, outcome, reason, runId, null, CancellationToken.None);
            return (reason, result);
        }
    }

    private async Task<(bool IsDone, string? Problem)> LookAsync(PortalVisit visit, PortalOperation operation, PortalValues values, CancellationToken ct)
    {
        var proof = operation.Proof!;
        var steps = await procedure.RunAsync(visit, proof.Steps, values, ct);
        if (steps.Problem is { } problem)
            return (false, problem);

        return await PortalProcedure.LookForAsync(visit, [(Done, proof.Done), (Missing, proof.Missing)], values, ct) switch
        {
            (Done, _) => (true, null),
            (Missing, _) => (false, null),
            var (_, reason) => (false, reason ?? PortalReasons.PageChanged),
        };
    }

    // The filing is there: a receipt that does not come down does not turn it into a failure.
    private async Task<PortalStepsResult> ReceiptAsync(PortalVisit visit, PortalOperation operation, PortalValues values, CancellationToken ct) =>
        operation.Proof?.Receipt is { } receipt ? await procedure.RunAsync(visit, [receipt], values, ct) : new PortalStepsResult(null, [], []);

    private async Task FinishAsync(PortalVisit visit, PortalPlan plan, CancellationToken ct)
    {
        await signIn.KeepAsync(visit, plan.Connection, ct);
        if (plan.Operation is not { Kind: PortalOperationKind.Submit, DueDay: { } day } || plan.Period is not { } period)
            return;

        var next = period.Next().Due(day).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        await store.ChangeAsync(plan.Connection.OrgId, plan.Connection.Id, row => row.NextNeededAt = row.NextNeededAt is { } known && known > next ? known : next, ct);
    }

    private static PortalOutcome About(PortalPlan plan, PortalOutcome outcome)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["portal"] = plan.Connection.Label,
            ["operation"] = plan.Operation.Name.It,
            ["operationEn"] = plan.Operation.Name.En,
            ["houses"] = plan.Houses.Count.ToString(CultureInfo.InvariantCulture),
        };
        if (plan.Period is { } period)
        {
            facts["period"] = NameOf(period, "it-IT");
            facts["periodEn"] = NameOf(period, "en-GB");
            if (plan.Operation.DueDay is { } day)
            {
                facts["due"] = period.Due(day).ToString("d MMMM", CultureInfo.GetCultureInfo("it-IT"));
                facts["dueEn"] = period.Due(day).ToString("d MMMM", CultureInfo.GetCultureInfo("en-GB"));
            }
        }

        return outcome with { ConnectionId = plan.Connection.Id, Facts = facts };
    }

    private static string NameOf(PortalPeriod period, string culture) =>
        period.Kind == PortalPeriodKind.Month ? period.Start.ToString("MMMM yyyy", CultureInfo.GetCultureInfo(culture)) : period.ToString();

    private static PortalValues ValuesOf(PortalPeriod? period, PortalHouse? house, IReadOnlyDictionary<string, string> inputs)
    {
        var values = new Dictionary<string, string>(period?.Values() ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var (name, value) in inputs)
            values[$"input.{name}"] = value;
        if (house is not null)
        {
            values["house.name"] = house.Name;
            // A missing code stays missing: a filing with a hole is worse than none.
            if (CinFormat.Normalize(house.Cin) is { Length: > 0 } cin)
                values["house.cin"] = cin;
            if (!string.IsNullOrWhiteSpace(house.RegionalCode))
                values["house.code"] = house.RegionalCode;
        }

        return new PortalValues(values);
    }

    private static PortalAccessOutcome OutcomeOf(string? problem) =>
        problem is null ? PortalAccessOutcome.Ok : PortalReasons.IsAccess(problem) ? PortalAccessOutcome.NeedsPerson : PortalAccessOutcome.Failed;

    private sealed record PortalPlan(
        PortalConnection Connection, PortalCard Card, PortalOperation Operation, PortalPeriod? Period, IReadOnlyList<PortalHouse> Houses, IReadOnlyDictionary<string, string> Values);
}

internal sealed record PortalHouse(Guid Id, string Name, string? Cin, string? RegionalCode);
