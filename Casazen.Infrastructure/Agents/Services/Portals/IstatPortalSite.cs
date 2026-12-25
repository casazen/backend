using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>
/// The site of a region as one of the connected sites: its card says with these names how the month is sent and where its receipt is. Only a card somebody tried with a real account may
/// send, also where the settings let the others be tried.
/// </summary>
public sealed class IstatPortalSite(IPortalCatalog catalog, IPortalWork work, PortalReceipts receipts, IFeatureFlags featureFlags) : IIstatSite
{
    public const string SubmitOperation = "istat-month-submit";

    public const string ReceiptOperation = "istat-month-receipt";

    private const string Family = "istat-month";

    private const int MostBytes = 5_000_000;

    public async Task<IstatSiteCheck> CheckAsync(IstatSiteWork about, string? regionIstatCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(about);

        var card = regionIstatCode is null
            ? null
            : catalog.Cards.Where(card => card.Regions.Contains(regionIstatCode, StringComparer.Ordinal) && card.Operations.Any(operation => operation.Key.StartsWith(Family, StringComparison.Ordinal)))
                .OrderByDescending(card => card.Status == PortalCardStatus.Verified).ThenByDescending(card => SubmitOf(card) is not null).FirstOrDefault();
        if (card is null)
            return new IstatSiteCheck(IstatBlockCodes.SiteUnknown, null, null, null, false);

        var submit = SubmitOf(card);
        if (card.Status != PortalCardStatus.Verified)
            return Of(submit is null ? IstatBlockCodes.SiteToVerifyReadOnly : IstatBlockCodes.SiteToVerify, false);
        if (!featureFlags.IsOn(FeatureFlags.AgentBrowser))
            return Of(submit is null ? IstatBlockCodes.SiteReadOnly : IstatBlockCodes.SiteOff, false);

        var receipt = ReceiptOf(card) is { } read && (await work.PreviewAsync(JobOf(about, card, read), ct)).Ok;
        return Of(submit is null ? IstatBlockCodes.SiteReadOnly : BlockOf(await work.PreviewAsync(JobOf(about, card, submit), ct)), receipt);

        IstatSiteCheck Of(string? block, bool canRead) => new(block, card.Key, card.Name.It, card.Name.En, canRead);
    }

    public async Task<IstatSiteAnswer> SendAsync(IstatSiteWork about, string portalKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(about);
        if (catalog.Find(portalKey) is not { Status: PortalCardStatus.Verified } card || SubmitOf(card) is not { } operation)
            return new IstatSiteAnswer(IstatSiteResult.NotDone, PortalReasons.NotVerified);

        var outcome = await work.DoAsync(JobOf(about, card, operation), ct);
        var result = outcome.ReasonCode switch
        {
            PortalReasons.Submitted => IstatSiteResult.Sent,
            PortalReasons.AlreadyDone => IstatSiteResult.AlreadyThere,
            PortalReasons.SubmitRejected => IstatSiteResult.Refused,
            PortalReasons.SubmitUncertain => IstatSiteResult.Uncertain,
            // Every other reason comes before the click that sends: after it the site says one of the ones above.
            _ => IstatSiteResult.NotDone,
        };
        return await AnswerAsync(about, outcome, result, ct);
    }

    public async Task<IstatSiteAnswer> FindReceiptAsync(IstatSiteWork about, string portalKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(about);
        if (catalog.Find(portalKey) is not { Status: PortalCardStatus.Verified } card || ReceiptOf(card) is not { } operation)
            return new IstatSiteAnswer(IstatSiteResult.NotDone, PortalReasons.NotVerified);

        var outcome = await work.DoAsync(JobOf(about, card, operation), ct);
        return await AnswerAsync(about, outcome, outcome is { Ok: true, Receipts.Count: > 0 } ? IstatSiteResult.AlreadyThere : IstatSiteResult.NotDone, ct);
    }

    private async Task<IstatSiteAnswer> AnswerAsync(IstatSiteWork about, PortalOutcome outcome, IstatSiteResult result, CancellationToken ct)
    {
        var answer = new IstatSiteAnswer(result, outcome.ReasonCode) { ConnectionId = outcome.ConnectionId, Facts = outcome.Facts };
        if (outcome.Receipts.LastOrDefault() is not { } name || outcome.ConnectionId is not { } connection)
            return answer;

        answer = answer with { ReceiptAddress = $"/api/agents/portals/{connection}/receipts/{name}" };
        if (await receipts.OpenAsync(about.OrgId, connection, name, ct) is not { } file)
            return answer;

        await using var content = file.Content;
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        return buffer.Length > MostBytes ? answer : answer with { Receipt = buffer.ToArray() };
    }

    private static string? BlockOf(PortalOutcome preview) => preview switch
    {
        { Ok: true } => null,
        // The access is there and the site no longer takes its password: the person is asked for the new one when the month is sent.
        { ConnectionId: not null } when PortalReasons.IsRefusal(preview.ReasonCode) => null,
        { ReasonCode: PortalReasons.OperationNotAllowed } => IstatBlockCodes.SiteNotAllowed,
        { ReasonCode: PortalReasons.InputMissing } => IstatBlockCodes.SiteDataMissing,
        { ReasonCode: AgentReasons.ToolDisabled } => IstatBlockCodes.SiteOff,
        _ => IstatBlockCodes.SiteNotConnected,
    };

    // One house at a time, or the first one that stops would leave the others in doubt.
    private static PortalOperation? SubmitOf(PortalCard card) =>
        card.Operation(SubmitOperation) is { Kind: PortalOperationKind.Submit, Period: PortalPeriodKind.Month, PerHouse: true } operation ? operation : null;

    private static PortalOperation? ReceiptOf(PortalCard card) =>
        card.Operation(ReceiptOperation) is { Kind: PortalOperationKind.Read, Period: PortalPeriodKind.Month, PerHouse: true } operation ? operation : null;

    private static PortalJob JobOf(IstatSiteWork about, PortalCard card, PortalOperation operation)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["arrivals"] = about.Totals.Arrivals.ToString(CultureInfo.InvariantCulture),
            ["departures"] = about.Totals.Departures.ToString(CultureInfo.InvariantCulture),
            ["nights"] = about.Totals.Nights.ToString(CultureInfo.InvariantCulture),
        };
        return new PortalJob(
            about.OrgId, about.RunId, null, card.Key, operation.Key, operation.Kind, ComplianceLightRules.PeriodKey(about.Month), [about.PropertyId], [about.PropertyId],
            values.Where(value => operation.Inputs.ContainsKey(value.Key)).ToDictionary(value => value.Key, value => value.Value, StringComparer.Ordinal));
    }
}
