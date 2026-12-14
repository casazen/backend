using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.External.Meta;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed partial class MarketingSocialService
{
    private MetaSocialConnector Connector => connector ?? throw Invalid("marketing_social_unavailable");

    public async Task<MetaLinkView> MetaCompleteAsync(HostScope scope, MarketingStudio studio, string userId, string code, string state,
        CancellationToken ct)
    {
        RequireOrgWide(scope);
        var session = await Connector.CompleteAsync(scope, userId, code, state, ct);
        var candidates = MetaSocialConnector.CandidatesOf(session);
        return candidates.Count == 1
            ? await FinishLinkAsync(scope, studio, userId, session, candidates[0].Id, ct)
            : new MetaLinkView("pick", candidates, null, null, session.ReturnPath);
    }

    public async Task<MetaLinkView> MetaSelectAsync(HostScope scope, MarketingStudio studio, string userId, string pageId, CancellationToken ct)
    {
        RequireOrgWide(scope);
        var session = await Connector.SessionAsync(scope, userId, ct) ?? throw Invalid("marketing_social_link_expired");
        if (session.CompletedAt is not null) return await DoneAsync(scope, session, OutcomeOf(session), ct);
        return await FinishLinkAsync(scope, studio, userId, session, pageId, ct);
    }

    // A reload of the callback page: the code was single use, so the page asks where the link stands.
    public async Task<MetaLinkView> MetaSessionAsync(HostScope scope, string userId, CancellationToken ct)
    {
        RequireOrgWide(scope);
        var session = await Connector.SessionAsync(scope, userId, ct);
        if (session is null) return new MetaLinkView("none", [], null, null, null);
        if (session.CompletedAt is not null) return await DoneAsync(scope, session, OutcomeOf(session), ct);
        return session.UserToken is not null
            ? new MetaLinkView("pick", MetaSocialConnector.CandidatesOf(session), null, null, session.ReturnPath)
            : new MetaLinkView("none", [], null, null, session.ReturnPath);
    }

    private async Task<MetaLinkView> FinishLinkAsync(HostScope scope, MarketingStudio studio, string userId, MarketingSocialLinkSession session,
        string pageId, CancellationToken ct)
    {
        await Connector.SelectAsync(scope, userId, session, pageId, ct);
        var outcome = await RunPendingAsync(scope, studio, userId, session, ct);
        return await DoneAsync(scope, session, outcome, ct);
    }

    private async Task<MetaLinkView> DoneAsync(HostScope scope, MarketingSocialLinkSession session, MetaPublishOutcome? outcome, CancellationToken ct) =>
        new("done", [], await StatusAsync(scope, refresh: false, ct), outcome, session.ReturnPath);

    // Runs once per link session: the claim on PendingRunAt is atomic, so a second completion (a double click, two tabs) reads the stored outcome
    // and never publishes twice. The request is checked again as a normal «Pubblica» would.
    private async Task<MetaPublishOutcome?> RunPendingAsync(HostScope scope, MarketingStudio studio, string userId, MarketingSocialLinkSession session,
        CancellationToken ct)
    {
        if (session.PendingAssetId is not { } assetId) return null;
        var now = Now;
        var claimed = await db.MarketingSocialLinkSessions.Where(s => s.Id == session.Id && s.PendingRunAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.PendingRunAt, now), ct);
        if (claimed == 0)
        {
            var stored = await db.MarketingSocialLinkSessions.AsNoTracking().Where(s => s.Id == session.Id).Select(s => s.ResultJson).SingleOrDefaultAsync(ct);
            return Read(stored) ?? new MetaPublishOutcome("publishing", null, null);
        }

        MetaPublishOutcome outcome;
        try
        {
            var platforms = (session.PendingPlatforms ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            var response = await PublishAsync(scope, studio, assetId, new PublishSocialRequest(platforms, session.PendingScheduledAt), userId, ct);
            outcome = response.Outcome == ConnectRequired
                ? new MetaPublishOutcome("error", null, "marketing_social_reconnect_required")
                : new MetaPublishOutcome(response.Outcome, response.Post, null);
        }
        catch (DomainException e)
        {
            outcome = new MetaPublishOutcome("error", null, e.Code);
        }
        catch (NotFoundException e)
        {
            outcome = new MetaPublishOutcome("error", null, e.Code ?? "marketing_asset_not_found");
        }

        var json = JsonSerializer.Serialize(outcome, Json);
        await db.MarketingSocialLinkSessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ResultJson, json), ct);
        session.ResultJson = json;
        logger.LogInformation("Meta link of org {OrgId}: the waiting «Pubblica» ran once ({Outcome} {Error})", scope.OrgId, outcome.Outcome, outcome.Error);
        return outcome;
    }

    private static MetaPublishOutcome? OutcomeOf(MarketingSocialLinkSession session) => Read(session.ResultJson);

    private static MetaPublishOutcome? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<MetaPublishOutcome>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void RequireOrgWide(HostScope scope)
    {
        if (!scope.IsOrgWide) throw new DomainForbiddenException("marketing_social_org_only", "marketing_social_org_only");
    }
}
