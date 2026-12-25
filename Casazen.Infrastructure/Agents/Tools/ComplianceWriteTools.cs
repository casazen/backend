using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Regulatory;
using Casazen.Infrastructure.Regulatory.External;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record ReceiptFetchInput(string? After);

/// <summary>The same download as the one of every morning, for the days it did not get: one place knows the portal, its limits and its refusals.</summary>
public sealed class AlloggiatiReceiptFetchTool(ComplianceDesk desk, AlloggiatiAccountReceipts receipts, ILogger<AlloggiatiReceiptFetchTool> logger) : AgentTool<ReceiptFetchInput>, IAgentToolModule
{
    // Each one is a call to the portal of the police, and a script waits a minute at most.
    private const int MostAtOnce = 8;

    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "alloggiati.receipt.fetch", 1, AgentToolEffect.ReversibleWrite, HostPermissions.AlloggiatiSubmit, FeatureFlags.HostTaskAutomation,
        """
        {
          "type": "object",
          "properties": {
            "after": { "type": "string", "maxLength": 60, "description": "The \"next\" of the call before, to go on from there. Missing in the first call." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Downloads from Alloggiati the receipts of the last 30 days that are not in the archive yet, a few at a time and the ones about to expire first. Call it again with \"next\" while there is one. "
        + "It stops at once for an account whose credentials were refused. It never sends a guest.");

    protected override async Task<AgentToolResult> ExecuteAsync(ReceiptFetchInput input, AgentToolCall call, CancellationToken ct)
    {
        if (!receipts.Enabled)
            return Done(new { available = false, downloaded = 0, missing = 0, next = (string?)null, accountsRefused = 0, accountsSilent = 0 }, ComplianceAgentCodes.DownloadOff);

        var review = await desk.ReadAsync(call, null, ct);
        var refused = review.Accounts.Count(a => a.Refused);
        // A place in the list and not a number of days: the ones downloaded, and those of an account refused meanwhile, leave it.
        var days = review.Accounts.Where(a => !a.Refused).SelectMany(a => a.Wanted.Select(day => (a.AccountKey, Day: day, Place: $"{day:O}/{a.AccountKey:N}")))
            .Where(d => string.CompareOrdinal(d.Place, input.After) > 0)
            .OrderBy(d => d.Place, StringComparer.Ordinal).ToList();
        var now = days.Take(MostAtOnce).ToList();
        if (call.DryRun)
            return Done(new { available = true, toDownload = days.Count, accountsRefused = refused }, Reason(refused, 0));

        var (downloaded, silent) = (0, 0);
        foreach (var account in now.GroupBy(d => d.AccountKey))
        {
            try
            {
                downloaded += await receipts.DownloadAsync(new AlloggiatiAccountTarget(call.OrgId, account.Key), account.Select(d => d.Day).ToList(), ct);
            }
            catch (InvalidDataException error) when (error.Message == AlloggiatiAccountReceipts.AuthenticationFailed)
            {
                refused++;
                logger.LogWarning("Alloggiati refused the credentials of account {AccountKey} of org {OrgId}: its receipts are not asked for again", account.Key, call.OrgId);
            }
            catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidDataException || (error is TaskCanceledException && !ct.IsCancellationRequested))
            {
                silent++;
                logger.LogWarning("Alloggiati gave no receipts for account {AccountKey} of org {OrgId} ({ErrorType})", account.Key, call.OrgId, error.GetType().Name);
            }
        }

        // Nobody answered at all: the step tries again by itself in a moment.
        if (silent > 0 && downloaded == 0 && refused == 0 && silent == now.Select(d => d.AccountKey).Distinct().Count())
            throw new TimeoutException("Alloggiati did not answer for any account.");

        return Done(
            new { available = true, downloaded, missing = now.Count - downloaded, next = days.Count > now.Count ? now[^1].Place : null, accountsRefused = refused, accountsSilent = silent },
            Reason(refused, silent));
    }

    private static string Reason(int refused, int silent) =>
        refused > 0 ? ComplianceAgentCodes.CredentialsRefused : silent > 0 ? ComplianceAgentCodes.PortalSilent : AgentReasons.Done;
}

public sealed record NoInput;

public sealed class ComplianceProofAttachTool(ComplianceDesk desk, IComplianceReviewFollowUp followUp) : AgentTool<NoInput>, IAgentToolModule
{
    private const int MostLinks = 10;

    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "compliance.proof.attach", 1, AgentToolEffect.ReversibleWrite, HostPermissions.AlloggiatiSubmit, null,
        """{ "type": "object", "properties": {}, "additionalProperties": false }""",
        AgentConfirmation.Never,
        "Puts each Alloggiati receipt on the bookings of the same account and day, one receipt on as many bookings as it covers. Only when the number of records in it is the one of the guests: "
        + "the others stay to be checked.");

    protected override async Task<AgentToolResult> ExecuteAsync(NoInput input, AgentToolCall call, CancellationToken ct)
    {
        var toFile = await followUp.ToFileAsync(call.OrgId, await desk.ReadAsync(call, null, ct), ct);
        var filed = call.DryRun ? 0 : await followUp.FileAsync(call.OrgId, call.UserId, toFile, ct);
        return Done(new { receipts = toFile.Count, filed, stays = toFile.Sum(f => f.BookingIds.Count) }) with
        {
            Evidence = call.DryRun ? [] : toFile.SelectMany(f => f.BookingIds).Take(MostLinks).Select(id => new AgentEvidence("booking", $"/app/short-rent/bookings/{id:D}")).ToList(),
        };
    }
}

public sealed class ComplianceReconcileTool(ComplianceDesk desk, IComplianceReviewFollowUp followUp) : AgentTool<NoInput>, IAgentToolModule
{
    private const int MostProblems = 20;

    public string Module => ComplianceDesk.Module;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "compliance.reconcile", 1, AgentToolEffect.ReversibleWrite, HostPermissions.AlloggiatiSubmit, null,
        """{ "type": "object", "properties": {}, "additionalProperties": false }""",
        AgentConfirmation.Never,
        "Compares what was sent with what the police and the region answered. Every problem gets one open activity with a person on it, and the solved ones are closed. It never sends or corrects "
        + "a report.");

    protected override async Task<AgentToolResult> ExecuteAsync(NoInput input, AgentToolCall call, CancellationToken ct)
    {
        var review = await desk.ReadAsync(call, null, ct);
        var culture = await desk.CultureAsync(call.OrgId, ct);
        var done = call.DryRun
            ? new ReviewFollowUp(review.Problems.Count, await followUp.CountUnassignedAsync(call.OrgId, review, ct), 0, 0)
            : await followUp.RaiseAsync(call.OrgId, call.UserId, review, ct);
        return Done(
            new
            {
                arrivals = ComplianceDesk.Count(review.Arrivals.Select(a => a.State)),
                istatMonths = ComplianceDesk.Count(review.IstatMonths.Select(m => m.State)),
                problemsTotal = done.Problems,
                raised = done.Raised,
                assigned = done.Assigned,
                closed = done.Closed,
                summary = ComplianceReviewTexts.Summary(review, culture),
                problems = ComplianceDesk.Problems(review, culture, MostProblems),
            },
            ComplianceOutcome.CodeOf(review));
    }
}
