using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>A browser signed in, or the reason there is none.</summary>
internal sealed record PortalEntry(PortalVisit? Visit, string ReasonCode);

/// <summary>
/// Signs in to a site with what its client entrusted. It tries once: at the first refusal the connection closes until a person writes something new, because a second try could lock
/// the account. It never answers a check that the visitor is a person, and never approves anything on a phone: there it stops and asks.
/// </summary>
public sealed class PortalSignIn(
    IPortalBrowser browser,
    IPortalCatalog catalog,
    PortalProcedure procedure,
    PortalStore store,
    PortalVault vault,
    PortalCodeChannels channels,
    IAgentReachReader reaches,
    IFeatureFlags featureFlags,
    IOptionsMonitor<PortalOptions> options,
    TimeProvider clock,
    ILogger<PortalSignIn> logger)
{
    private const string SignedIn = "signedIn";
    private const string Rejected = "rejected";
    private const string Locked = "locked";
    private const string Code = "code";
    private const string App = "app";
    private const string Release = "release";
    private const string Form = "form";

    private const int LoginTimeoutMs = 25_000;

    private static readonly TimeSpan MinCodeLife = TimeSpan.FromSeconds(4);

    /// <summary>The caller holds the turn of the connection (<see cref="PortalStore.TakeTurnAsync"/>) and ends the visit with <see cref="LeaveAsync"/>.</summary>
    internal async Task<PortalEntry> EnterAsync(PortalConnection connection, PortalCard card, Guid? runId, CancellationToken ct)
    {
        using var trace = PortalTrace.Start(PortalTrace.Access, connection.OrgId, runId).On(card);
        var entry = await TryEnterAsync(connection, card, runId, ct);
        trace.End(entry.ReasonCode);
        return entry;
    }

    private async Task<PortalEntry> TryEnterAsync(PortalConnection connection, PortalCard card, Guid? runId, CancellationToken ct)
    {
        if (!browser.IsConfigured)
            return new PortalEntry(null, PortalReasons.BrowserUnavailable);
        if (connection.Status == PortalConnectionStatus.Blocked)
            return new PortalEntry(null, connection.LastErrorCode ?? PortalReasons.PasswordRejected);

        var secrets = vault.Secrets(connection);
        var work = vault.Work(connection);
        var provider = connection.AccessKind == PortalAccessKind.SpidAutomatic ? catalog.SpidProviders.FirstOrDefault(known => known.Key == secrets.SpidProvider) : null;
        var holderIsGone = PortalConsent.OpensWithAPerson(connection.AccessKind) && !await IsInTheOrganizationAsync(connection.OrgId, connection.HolderUserId, ct);
        var obstacle = WhyNotAlone(connection, secrets, provider, holderIsGone);
        if (work.State is not null && (holderIsGone || obstacle == PortalReasons.ConsentMissing))
        {
            // What a yes opened closes with it: an access still open is not a reason to go on without.
            work = work with { State = null };
            await ForgetSessionAsync(connection, ct);
        }

        var state = work.State is not null && connection.SessionExpiresAt > store.Now ? work.State : null;
        if (state is null && obstacle is not null)
            return new PortalEntry(null, obstacle);

        // The person is signing in right now: when they are in, this work is woken.
        if (state is null && work.Assisted is { } assisted && assisted.ExpiresAt > store.Now)
            return new PortalEntry(null, PortalReasons.AccessNeeded);

        // A page of an earlier access still open on its code would send this one's code to nowhere.
        if (work.Pending is { } stale)
            await ForgetPendingAsync(connection, stale);

        var opening = await browser.OpenAsync(SessionFor(card, provider, state), ct);
        if (opening.Session is null)
            return new PortalEntry(null, opening.Error == PortalBrowserErrors.Busy ? PortalReasons.BrowserBusy : PortalReasons.BrowserFailed);

        var visit = new PortalVisit(browser, opening.Session, card, connection.OrgId, connection.Id, runId);
        var stays = false;
        try
        {
            await ChangeWorkAsync(connection, known => known with { Active = visit.Session }, ct);
            var entry = await GoInAsync(visit, connection, secrets, provider, obstacle, ct);
            stays = entry.Visit is not null || entry.ReasonCode is PortalReasons.CodeNeeded or PortalReasons.CodeAwaited;
            return entry;
        }
        finally
        {
            if (!stays)
                await LeaveAsync(visit, connection);
        }
    }

    internal async Task LeaveAsync(PortalVisit visit, PortalConnection connection)
    {
        await visit.CloseAsync();
        await ChangeWorkAsync(connection, work => work.Active == visit.Session ? work with { Active = null } : work, CancellationToken.None);
    }

    /// <summary>Types a code on the page that waits for it. The visit is closed here: who goes on uses the access that was kept.</summary>
    internal async Task<string> EnterCodeAsync(PortalConnection connection, PortalCard card, string code, string? userId, CancellationToken ct)
    {
        using var trace = PortalTrace.Start(PortalTrace.Code, connection.OrgId).On(card);
        if (vault.Work(connection).Pending is not { } pending || pending.ExpiresAt <= store.Now)
            return trace.End(PortalReasons.CodeExpired);

        var secrets = vault.Secrets(connection);
        var provider = pending.InSpid ? catalog.SpidProviders.FirstOrDefault(known => known.Key == secrets.SpidProvider) : null;
        var visit = new PortalVisit(browser, pending.BrowserSession, card, connection.OrgId, connection.Id, null, userId);
        try
        {
            return trace.End((await TypeCodeAsync(visit, connection, provider, code, ct)).ReasonCode);
        }
        finally
        {
            await visit.CloseAsync();
            await ChangeWorkAsync(connection, work => work.Pending?.BrowserSession == pending.BrowserSession ? work with { Pending = null } : work, CancellationToken.None);
        }
    }

    /// <summary>Keeps the access as it is now: the site renews it while it is used.</summary>
    internal async Task KeepAsync(PortalVisit visit, PortalConnection connection, CancellationToken ct)
    {
        var state = await visit.ActAsync(new PortalBrowserAction(PortalBrowserActions.State) { Hosts = visit.Card.Hosts }, ct);
        if (state.State is null)
            return;

        await store.ChangeAsync(
            connection.OrgId, connection.Id,
            row =>
            {
                // Closed or changed while the browser was at work: what it brings back is not wanted any more.
                if (row.Status == PortalConnectionStatus.Revoked || row.SecretCipher != connection.SecretCipher)
                    return;
                vault.Put(row, vault.Work(row) with { State = state.State });
                row.SessionExpiresAt = store.Now.AddMinutes(visit.Card.SessionMinutes);
                row.LastErrorCode = null;
            },
            ct);
    }

    internal static PortalBrowserSession SessionFor(PortalCard card, SpidProviderCard? provider, string? state) => new(
        [.. card.Hosts.Concat(provider?.Hosts ?? []).Distinct()],
        [.. card.ResourceHosts.Concat(provider?.ResourceHosts ?? []).Distinct()],
        // The password of the identity is never typed on the site, nor the one of the site on the provider.
        provider?.Hosts ?? card.SecretHosts,
        MaxSeconds: 900,
        IdleSeconds: 300,
        State: state);

    /// <summary>Null when CasaZen can sign in without the person.</summary>
    private string? WhyNotAlone(PortalConnection connection, PortalSecrets secrets, SpidProviderCard? provider, bool holderIsGone)
    {
        if (PortalConsent.VersionFor(connection.AccessKind) is { } version && (connection.ConsentAt is null || connection.ConsentTextVersion != version))
            return PortalReasons.ConsentMissing;

        switch (connection.AccessKind)
        {
            case PortalAccessKind.Assisted:
                return PortalReasons.AccessNeeded;
            case PortalAccessKind.SpidAutomatic:
                if (holderIsGone)
                    return PortalReasons.ConsentMissing;
                return !featureFlags.IsOn(FeatureFlags.AgentSpidAccess) || provider?.Automatic is null || !catalog.IsUsable(provider) || !secrets.HasPassword ? PortalReasons.AccessNeeded : null;
            case PortalAccessKind.OtpApp when secrets.HasPassword && PortalTotp.Parse(secrets.Totp) is null:
                return PortalReasons.CodeRejected;
            default:
                return secrets.HasPassword ? null : secrets.UserName is null ? PortalReasons.NotConnected : PortalReasons.PasswordRejected;
        }
    }

    private async Task<bool> IsInTheOrganizationAsync(Guid orgId, string? userId, CancellationToken ct) => userId is not null && await reaches.ReachAsync(orgId, userId, ct) is not null;

    private Task ForgetSessionAsync(PortalConnection connection, CancellationToken ct) => store.ChangeAsync(
        connection.OrgId, connection.Id,
        row =>
        {
            vault.Put(row, vault.Work(row) with { State = null });
            row.SessionExpiresAt = null;
        },
        ct);

    private async Task<PortalEntry> GoInAsync(PortalVisit visit, PortalConnection connection, PortalSecrets secrets, SpidProviderCard? provider, string? obstacle, CancellationToken ct)
    {
        var login = visit.Card.Login;
        var steps = provider is null ? login.Steps : login.Spid;
        var expected = new List<PortalExpectation> { new(SignedIn, login.SignedIn) };
        if (steps.FirstOrDefault(step => !step.Optional) is { Target.Count: > 0 } first)
            expected.Add(new PortalExpectation(Form, first.Target));
        var page = await visit.ActAsync(new PortalBrowserAction(PortalBrowserActions.Open) { Url = login.Url, Expect = expected, TimeoutMs = LoginTimeoutMs }, ct);
        if (page.Matched == SignedIn)
            return await SucceedAsync(visit, connection, PortalReasons.SessionReused, ct);
        if (page.Captcha || page.Error == PortalBrowserErrors.Captcha)
            return await FailAsync(connection, visit, PortalReasons.Captcha, ct);
        // A page that opened but is not the one of the card: the steps look for their elements, and may find them again.
        if (!page.Ok && page.Error != PortalBrowserErrors.Timeout)
            return await FailAsync(connection, visit, PortalVisit.ReasonOf(page), ct);
        if (obstacle is not null)
            return new PortalEntry(null, obstacle);

        if (provider?.Automatic is { } automatic)
        {
            var toList = await procedure.RunAsync(
                visit, [.. steps, new PortalStep { Do = PortalStepAction.Click, About = $"the entry «{provider.Name}» in the list of the identity providers", Target = provider.Choice }], PortalValues.None, ct, signingIn: true);
            if (toList.Problem is { } lost)
                return await FailAsync(connection, visit, lost, ct);
            var asked = await visit.ActAsync(Wait(new PortalExpectation(SignedIn, login.SignedIn), new PortalExpectation(Form, automatic.Asked)), ct);
            if (asked.Matched == SignedIn)
                return await SucceedAsync(visit, connection, PortalReasons.SignedIn, ct);
            if (!asked.Ok || asked.Captcha)
                return await FailAsync(connection, visit, asked.Captcha ? PortalReasons.Captcha : PortalVisit.ReasonOf(asked), ct);
            steps = automatic.Steps;
        }

        var codePage = provider is null ? login.Code : provider.Automatic!.Code;
        var byMessage = connection.AccessKind is PortalAccessKind.OtpEmail or PortalAccessKind.OtpSms or PortalAccessKind.SpidAutomatic;
        // Before the password: the code can arrive before the page that asks for it.
        if (byMessage && codePage is not null)
            await SetPendingAsync(connection, visit, provider is not null, ct);

        var typed = await procedure.RunAsync(visit, steps, new PortalValues(PortalValues.None.Plain, secrets), ct, signingIn: true);
        if (typed.Problem is { } problem)
            return await FailAsync(connection, visit, problem, ct);

        var answer = await visit.ActAsync(AfterPassword(login, provider, codePage), ct);
        if (answer.Matched != Code)
            return await AfterAsync(visit, connection, provider, answer, ct);

        if (connection.AccessKind == PortalAccessKind.OtpApp && PortalTotp.Parse(secrets.Totp) is { } totp)
        {
            // A code at the end of its life is refused by the site, and a refusal closes the connection.
            if (totp.Left(clock.GetUtcNow()) < MinCodeLife)
                await Task.Delay(MinCodeLife, ct);
            return await TypeCodeAsync(visit, connection, provider, totp.At(clock.GetUtcNow()), ct);
        }

        if (!byMessage)
            return await FailAsync(connection, visit, PortalReasons.AccessNeeded, ct);

        await SetPendingAsync(connection, visit, provider is not null, ct);
        var arrives = channels.ArrivesAlone(connection.AccessKind, connection.OrgId);
        await store.LogAsync(connection, PortalAccessLogKind.Code, PortalAccessOutcome.NeedsPerson, arrives ? PortalReasons.CodeAwaited : PortalReasons.CodeNeeded, visit.RunId, visit.UserId, ct);
        return new PortalEntry(null, arrives ? PortalReasons.CodeAwaited : PortalReasons.CodeNeeded);
    }

    private async Task<PortalEntry> TypeCodeAsync(PortalVisit visit, PortalConnection connection, SpidProviderCard? provider, string code, CancellationToken ct)
    {
        var page = provider is null ? visit.Card.Login.Code : provider.Automatic?.Code;
        if (page is null)
            return new PortalEntry(null, PortalReasons.PageChanged);

        var typed = await procedure.RunAsync(visit, page.Steps, new PortalValues(PortalValues.None.Plain, Code: code), ct, signingIn: true);
        if (typed.Problem is { } problem)
            return await FailAsync(connection, visit, problem, ct);

        var expected = new List<PortalExpectation> { new(Rejected, page.Rejected), new(SignedIn, visit.Card.Login.SignedIn) };
        if (provider?.Automatic is { ReleaseAsked.Count: > 0 } automatic)
            expected.Add(new PortalExpectation(Release, automatic.ReleaseAsked));
        var answer = await visit.ActAsync(Wait([.. expected]), ct);
        if (answer.Matched == Rejected)
        {
            // A person can mistype a code, and sees it. A code made here from a key can only mean that the key is wrong. A message can come late once: another refusal with nobody
            // watching is one step closer to an account that the site locks.
            var alone = visit.UserId is null;
            if (connection.AccessKind == PortalAccessKind.OtpApp || (alone && vault.Work(connection).CodeRefusedAlone))
                return await RefuseAsync(visit, connection, PortalReasons.CodeRejected, ct);
            if (alone)
                await ChangeWorkAsync(connection, work => work with { CodeRefusedAlone = true }, ct);
            return await FailAsync(connection, visit, PortalReasons.CodeRejected, ct);
        }

        if (answer.Ok)
            await store.LogAsync(connection, PortalAccessLogKind.Code, PortalAccessOutcome.Ok, PortalReasons.CodeAccepted, visit.RunId, visit.UserId, ct);
        return await AfterAsync(visit, connection, provider, answer, ct);
    }

    private async Task<PortalEntry> AfterAsync(PortalVisit visit, PortalConnection connection, SpidProviderCard? provider, PortalBrowserReply answer, CancellationToken ct)
    {
        if (answer.Matched == Release)
        {
            var released = await procedure.RunAsync(visit, provider!.Automatic!.Release, PortalValues.None, ct, signingIn: true);
            if (released.Problem is { } problem)
                return await FailAsync(connection, visit, problem, ct);
            answer = await visit.ActAsync(Wait(new PortalExpectation(SignedIn, visit.Card.Login.SignedIn)), ct);
        }

        return answer.Matched switch
        {
            SignedIn => await SucceedAsync(visit, connection, PortalReasons.SignedIn, ct),
            Rejected => await RefuseAsync(visit, connection, PortalReasons.PasswordRejected, ct),
            Locked => await RefuseAsync(visit, connection, PortalReasons.AccountLocked, ct),
            App => await FailAsync(connection, visit, PortalReasons.AccessNeeded, ct),
            _ => await FailAsync(connection, visit, answer.Captcha ? PortalReasons.Captcha : PortalVisit.ReasonOf(answer), ct),
        };
    }

    private async Task<PortalEntry> SucceedAsync(PortalVisit visit, PortalConnection connection, string reasonCode, CancellationToken ct)
    {
        await KeepAsync(visit, connection, ct);
        await ChangeWorkAsync(connection, work => work with { Pending = null, CodeRefusedAlone = false }, ct);
        await store.LogAsync(connection, PortalAccessLogKind.Login, PortalAccessOutcome.Ok, reasonCode, visit.RunId, visit.UserId, ct);
        if (connection is { AccessKind: PortalAccessKind.SpidAutomatic, HolderUserId: { } holder } && reasonCode == PortalReasons.SignedIn)
            await store.RingAsync(connection.OrgId, holder, PortalNotificationTypes.AutomaticAccess, connection.Id, $"portal-access:{Guid.NewGuid():N}", ct);
        logger.LogInformation("Signed in to portal {Portal} for connection {ConnectionId} of org {OrgId}: {Reason}", visit.Card.Key, connection.Id, connection.OrgId, reasonCode);
        return new PortalEntry(visit, reasonCode);
    }

    private async Task<PortalEntry> RefuseAsync(PortalVisit visit, PortalConnection connection, string reasonCode, CancellationToken ct)
    {
        await store.ChangeAsync(
            connection.OrgId, connection.Id,
            row =>
            {
                row.Status = PortalConnectionStatus.Blocked;
                row.LastErrorCode = reasonCode;
                row.SessionExpiresAt = null;
                vault.Put(row, new PortalWork { Report = vault.Work(row).Report });
                // What the site refused is not kept: nothing can try it a second time.
                var secrets = vault.Secrets(row);
                if (reasonCode == PortalReasons.PasswordRejected)
                    vault.Put(row, secrets with { Password = null });
                else if (reasonCode == PortalReasons.CodeRejected)
                    vault.Put(row, secrets with { Totp = null });
            },
            ct);
        await store.LogAsync(connection, PortalAccessLogKind.Login, PortalAccessOutcome.Rejected, reasonCode, visit.RunId, visit.UserId, ct);
        foreach (var user in new[] { connection.HolderUserId, connection.CreatedByUserId }.OfType<string>().Distinct(StringComparer.Ordinal))
            await store.RingAsync(connection.OrgId, user, PortalNotificationTypes.Stopped, connection.Id, $"portal-stopped:{connection.Id:N}:{store.Now:yyyyMMddHHmm}", ct);
        logger.LogWarning("Portal {Portal} refused connection {ConnectionId} of org {OrgId}: {Reason}. It is closed until a person writes something new", visit.Card.Key, connection.Id, connection.OrgId, reasonCode);
        return new PortalEntry(null, reasonCode);
    }

    private async Task<PortalEntry> FailAsync(PortalConnection connection, PortalVisit visit, string reasonCode, CancellationToken ct)
    {
        await store.ChangeAsync(
            connection.OrgId, connection.Id,
            row =>
            {
                row.LastErrorCode = reasonCode;
                vault.Put(row, vault.Work(row) with { Pending = null });
            },
            ct);
        var outcome = PortalReasons.IsAccess(reasonCode) ? PortalAccessOutcome.NeedsPerson : reasonCode == PortalReasons.CodeRejected ? PortalAccessOutcome.Rejected : PortalAccessOutcome.Failed;
        await store.LogAsync(connection, PortalAccessLogKind.Login, outcome, reasonCode, visit.RunId, visit.UserId, ct);
        return new PortalEntry(null, reasonCode);
    }

    private Task SetPendingAsync(PortalConnection connection, PortalVisit visit, bool inSpid, CancellationToken ct)
    {
        var now = store.Now;
        var pending = new PortalPendingLogin(visit.Session, inSpid, now, now.AddMinutes(options.CurrentValue.CodeMinutes));
        return ChangeWorkAsync(
            connection,
            // A code that already arrived stays: it is the one of this access.
            work => work with { Active = null, Pending = work.Pending is { } known && known.BrowserSession == visit.Session ? known with { ExpiresAt = pending.ExpiresAt } : pending },
            ct);
    }

    private async Task ForgetPendingAsync(PortalConnection connection, PortalPendingLogin pending)
    {
        await browser.CloseAsync(pending.BrowserSession);
        await ChangeWorkAsync(connection, work => work.Pending?.BrowserSession == pending.BrowserSession ? work with { Pending = null } : work, CancellationToken.None);
    }

    private Task ChangeWorkAsync(PortalConnection connection, Func<PortalWork, PortalWork> change, CancellationToken ct) =>
        store.ChangeAsync(connection.OrgId, connection.Id, row => vault.Put(row, change(vault.Work(row))), ct);

    // «Refused» comes first: a page that still shows the last access next to the refusal must not count as a success.
    private static PortalBrowserAction AfterPassword(PortalLogin login, SpidProviderCard? provider, PortalCodePage? code)
    {
        var expected = new List<PortalExpectation>();
        void Add(string name, IReadOnlyList<PortalLocator>? any)
        {
            if (any is { Count: > 0 })
                expected.Add(new PortalExpectation(name, any));
        }

        Add(Locked, provider is null ? login.Locked : provider.Automatic!.Locked);
        Add(Rejected, provider is null ? login.Rejected : provider.Automatic!.Rejected);
        Add(App, provider?.Automatic?.AppAsked);
        Add(Code, code?.Asked);
        Add(Release, provider?.Automatic?.ReleaseAsked);
        Add(SignedIn, login.SignedIn);
        return Wait([.. expected]);
    }

    private static PortalBrowserAction Wait(params PortalExpectation[] expected) => new(PortalBrowserActions.Wait) { Expect = expected, TimeoutMs = LoginTimeoutMs };
}
