using System.Globalization;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Agents.Services.Observability;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>Tries a connection from the access to the readings, and tells what it found. It sends nothing to the site.</summary>
public sealed class PortalChecker(PortalStore store, IPortalCatalog catalog, PortalSignIn signIn, PortalProcedure procedure, PortalWorker worker, PortalVault vault, PortalWaits waits)
{
    private const int MinCodeLength = 5;

    public async Task CheckAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        await using var turn = await store.TakeTurnAsync(orgId, id, ct);
        if (await store.FindAsync(orgId, id, ct) is not { Status: PortalConnectionStatus.Testing } connection || catalog.Find(connection.PortalKey) is not { } card)
            return;

        using var trace = PortalTrace.Start(PortalTrace.Check, orgId).On(card);
        if (turn is null)
        {
            await StopAsync(connection, trace.End(PortalReasons.Busy), ct);
            return;
        }

        var entry = await signIn.EnterAsync(connection, card, null, ct);
        if (entry.Visit is not { } visit)
        {
            trace.End(entry.ReasonCode);
            // A code can still arrive: the check goes on from there.
            if (entry.ReasonCode is PortalReasons.CodeNeeded or PortalReasons.CodeAwaited)
                await store.ChangeAsync(orgId, id, row => row.LastErrorCode = entry.ReasonCode, ct);
            else
                await StopAsync(connection, entry.ReasonCode, ct);
            return;
        }

        try
        {
            var report = await LookAsync(visit, connection, card, ct);
            await store.ChangeAsync(
                orgId, id,
                row =>
                {
                    if (row.Status != PortalConnectionStatus.Testing)
                        return;
                    row.Status = PortalConnectionStatus.Connected;
                    row.LastCheckAt = report.At;
                    row.LastErrorCode = null;
                    row.NextNeededAt ??= PortalDue.Next(card, row, store.Today);
                    vault.Put(row, vault.Work(row) with { Report = report });
                },
                ct);
            trace.End(report.Operations.FirstOrDefault(tried => !tried.Ok)?.ReasonCode ?? PortalReasons.ReadDone);
        }
        finally
        {
            trace.Acted(visit.Actions);
            await signIn.LeaveAsync(visit, connection);
        }

        await waits.WakeAsync(orgId, id, ct);
    }

    private async Task<PortalCheckReport> LookAsync(PortalVisit visit, PortalConnection connection, PortalCard card, CancellationToken ct)
    {
        var houses = await worker.HousesOfAsync(connection, card, ct);
        var found = new List<Guid>();
        var unknown = 0;
        if (card.Houses is { } list)
        {
            var read = await procedure.RunAsync(visit, list.Steps, PortalValues.None, ct);
            var rows = read.Readings.FirstOrDefault(reading => reading.Name == list.Table)?.Rows ?? [];
            // The first line holds the titles of the columns.
            foreach (var row in rows.Select((cells, at) => (cells, at)))
            {
                if (houses.FirstOrDefault(house => IsIn(row.cells, house)) is { } house)
                    found.Add(house.Id);
                else if (row.at > 0)
                    unknown++;
            }
        }

        var tried = new List<PortalOperationCheck>();
        foreach (var operation in card.Operations.Where(operation => connection.AllowedOperations.Contains(operation.Key, StringComparer.Ordinal)))
            tried.Add(await worker.TryAsync(visit, connection, operation, houses, ct));

        return new PortalCheckReport(
            store.Now, [.. found.Distinct()], card.Houses is null ? [] : [.. houses.Select(house => house.Id).Except(found)], unknown, tried);
    }

    private static bool IsIn(IReadOnlyList<string> cells, PortalHouse house)
    {
        var known = cells.Select(Plain).ToList();
        return Has(CinFormat.Normalize(house.Cin)) || Has(house.RegionalCode) || known.Contains(Plain(house.Name), StringComparer.Ordinal);

        bool Has(string? code) => Plain(code) is { Length: >= MinCodeLength } text && known.Contains(text, StringComparer.Ordinal);
    }

    private static string Plain(string? text) =>
        text is null
            ? string.Empty
            : string.Concat(text.Normalize(NormalizationForm.FormD).Where(letter => char.IsLetterOrDigit(letter) && CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark)).ToUpperInvariant();

    private Task StopAsync(PortalConnection connection, string reasonCode, CancellationToken ct) => store.ChangeAsync(
        connection.OrgId, connection.Id,
        row =>
        {
            // Refused by the site: the access already closed the connection.
            if (row.Status != PortalConnectionStatus.Testing)
                return;
            row.Status = PortalConnectionStatus.Draft;
            row.LastErrorCode = reasonCode;
            row.LastCheckAt = store.Now;
        },
        ct);
}
