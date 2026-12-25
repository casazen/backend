using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The page of the site, seen by the person who signs in. The pictures go to that person only, and neither they nor the keys pressed are kept.</summary>
public sealed class PortalAssistedAccess(
    PortalStore store,
    IPortalCatalog catalog,
    IPortalBrowser browser,
    PortalVault vault,
    PortalSignIn signIn,
    PortalFollowUp followUp,
    IAgentReachReader reaches,
    IOptionsMonitor<PortalOptions> options) : IPortalAssistedAccess
{
    private const string SignedIn = "signedIn";

    private const int LookTimeoutMs = 500;

    private const int OpenTimeoutMs = 25_000;

    private static readonly HashSet<string> Inputs = new(StringComparer.Ordinal)
    {
        PortalBrowserActions.Pointer, PortalBrowserActions.Type, PortalBrowserActions.Key, PortalBrowserActions.Scroll,
    };

    public async Task<PortalAssistedView> StartAsync(Guid orgId, string userId, Guid id, int? width, int? height, CancellationToken ct)
    {
        var (connection, card) = await FindAsync(orgId, userId, id, ct);
        if (!browser.IsConfigured)
            throw PortalErrors.Stopped(PortalReasons.BrowserUnavailable);
        if (!vault.IsReady)
            throw new Core.Exceptions.DomainConflictException(PortalReasons.SecretsUnavailable, "PortalSecretsUnavailable");

        var work = vault.Work(connection);
        if (work.Assisted is { } known && known.ExpiresAt > store.Now)
        {
            if (known.UserId != userId)
                throw PortalErrors.Stopped(PortalReasons.Busy);
            await browser.CloseAsync(known.BrowserSession);
        }

        using var trace = PortalTrace.Start(PortalTrace.Assisted, orgId).On(card);

        // The person chooses their identity provider on the page of the site: the browser may go to all of them, and nowhere else.
        var hosts = card.Login.Spid.Count > 0 || card.Access.Contains(PortalAccessKind.Assisted) ? catalog.SpidProviders : [];
        var seconds = options.CurrentValue.AssistedMinutes * 60;
        var opening = await browser.OpenAsync(
            new PortalBrowserSession(
                [.. card.Hosts.Concat(hosts.SelectMany(provider => provider.Hosts)).Distinct()],
                [.. card.ResourceHosts.Concat(hosts.SelectMany(provider => provider.ResourceHosts)).Distinct()],
                [], seconds, seconds, width, height),
            ct);
        if (opening.Session is null)
            throw PortalErrors.Stopped(trace.End(opening.Error == PortalBrowserErrors.Busy ? PortalReasons.BrowserBusy : PortalReasons.BrowserFailed));

        var session = new PortalAssistedSession(opening.Session, userId, store.Now.AddSeconds(seconds));
        await ChangeAsync(connection, known => known with { Assisted = session }, ct);
        var page = await browser.ActAsync(opening.Session, new PortalBrowserAction(PortalBrowserActions.Open) { Url = card.Login.Url, TimeoutMs = OpenTimeoutMs }, ct);
        if (page.Error is PortalBrowserErrors.SiteDown or PortalBrowserErrors.HostNotAllowed or PortalBrowserErrors.BrowserFailed or PortalBrowserErrors.Refused)
        {
            await EndAsync(connection, session);
            throw PortalErrors.Stopped(trace.End(PortalVisit.ReasonOf(page)));
        }

        // The page is there and waits for the person.
        trace.End(PortalReasons.AccessNeeded);
        return new PortalAssistedView(PortalAssistedState.Open, session.ExpiresAt, page.Host);
    }

    public async Task<PortalAssistedView> StateAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var (connection, card) = await FindAsync(orgId, userId, id, ct);
        if (Mine(connection, userId) is not { } session)
            return Ended;

        var look = await browser.ActAsync(
            session.BrowserSession,
            new PortalBrowserAction(PortalBrowserActions.Wait) { Expect = [new PortalExpectation(SignedIn, card.Login.SignedIn)], TimeoutMs = LookTimeoutMs },
            ct);
        if (look.Error is PortalBrowserErrors.SessionGone or PortalBrowserErrors.BrowserFailed)
        {
            await EndAsync(connection, session);
            return Ended;
        }

        if (look.Matched != SignedIn)
            return new PortalAssistedView(PortalAssistedState.Open, session.ExpiresAt, look.Host);

        // Two looks at the same moment must not finish the same access twice.
        var mine = false;
        await store.ChangeAsync(
            orgId, id,
            row =>
            {
                var work = vault.Work(row);
                mine = work.Assisted?.BrowserSession == session.BrowserSession;
                if (!mine)
                    return;
                vault.Put(row, work with { Assisted = null, CodeRefusedAlone = false });
                if (row.AccessKind == PortalAccessKind.Assisted)
                    row.HolderUserId = userId;
                // The person proved the site lets them in: the refusal of before is over.
                if (row.Status == PortalConnectionStatus.Blocked)
                    row.Status = PortalConnectionStatus.Draft;
            },
            ct);
        if (!mine)
            return SignedInView;

        using var trace = PortalTrace.Start(PortalTrace.Assisted, orgId).On(card);
        try
        {
            await signIn.KeepAsync(new PortalVisit(browser, session.BrowserSession, card, orgId, id, null, userId), connection, ct);
        }
        finally
        {
            await browser.CloseAsync(session.BrowserSession);
        }

        await store.LogAsync(connection, PortalAccessLogKind.Login, PortalAccessOutcome.Ok, PortalReasons.SignedInByPerson, null, userId, ct);
        trace.End(PortalReasons.SignedInByPerson);
        await followUp.EnteredAsync(orgId, id, ct);
        return SignedInView;
    }

    public async Task<PortalBrowserReply?> FrameAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var (connection, _) = await FindAsync(orgId, userId, id, ct);
        return Mine(connection, userId) is { } session && await browser.ActAsync(session.BrowserSession, new PortalBrowserAction(PortalBrowserActions.Frame), ct) is { Ok: true, Image: not null } frame
            ? frame
            : null;
    }

    public async Task InputAsync(Guid orgId, string userId, Guid id, PortalBrowserAction input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!Inputs.Contains(input.Kind))
            throw PortalErrors.Invalid("portal_input_invalid", "PortalInputInvalid");

        var (connection, _) = await FindAsync(orgId, userId, id, ct);
        if (Mine(connection, userId) is not { } session)
            throw PortalErrors.Stopped(PortalReasons.CodeExpired);
        if (await browser.ActAsync(session.BrowserSession, input, ct) is { Ok: false, Error: PortalBrowserErrors.InvalidAction })
            throw PortalErrors.Invalid("portal_input_invalid", "PortalInputInvalid");
    }

    public async Task StopAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var (connection, _) = await FindAsync(orgId, userId, id, ct);
        if (Mine(connection, userId) is { } session)
            await EndAsync(connection, session);
    }

    private static PortalAssistedView Ended { get; } = new(PortalAssistedState.Ended, null, null);

    private static PortalAssistedView SignedInView { get; } = new(PortalAssistedState.SignedIn, null, null);

    private async Task<(PortalConnection Connection, PortalCard Card)> FindAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var reach = await reaches.ReachAsync(orgId, userId, ct) ?? throw AgentErrors.NoAccess();
        if (await store.FindAsync(orgId, id, ct) is not { } connection || !reach.ReachesAll(connection.PropertyIds) || catalog.Find(connection.PortalKey) is not { } card)
            throw PortalErrors.NotFound();
        if (connection.Status == PortalConnectionStatus.Revoked)
            throw PortalErrors.Stopped(PortalReasons.Revoked);
        // The identity on the page is the one of its holder: nobody else signs in in its place.
        if (PortalConsent.IsPersonal(connection.AccessKind) && connection.HolderUserId != userId)
            throw PortalErrors.NotTheHolder();
        return catalog.IsUsable(card) ? (connection, card) : throw PortalErrors.Invalid(PortalReasons.NotVerified, "PortalNotVerified");
    }

    // Only who opened the page sees it: on it there can be their identity.
    private PortalAssistedSession? Mine(PortalConnection connection, string userId) =>
        vault.Work(connection).Assisted is { } session && session.UserId == userId && session.ExpiresAt > store.Now ? session : null;

    private async Task EndAsync(PortalConnection connection, PortalAssistedSession session)
    {
        await browser.CloseAsync(session.BrowserSession);
        await ChangeAsync(connection, work => work.Assisted?.BrowserSession == session.BrowserSession ? work with { Assisted = null } : work, CancellationToken.None);
    }

    private Task ChangeAsync(PortalConnection connection, Func<PortalWork, PortalWork> change, CancellationToken ct) =>
        store.ChangeAsync(connection.OrgId, connection.Id, row => vault.Put(row, change(vault.Work(row))), ct);
}
