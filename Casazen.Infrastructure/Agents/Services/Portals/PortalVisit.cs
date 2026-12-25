using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>One browser open on one site for one connection.</summary>
internal sealed class PortalVisit(IPortalBrowser browser, string session, PortalCard card, Guid orgId, Guid connectionId, Guid? runId, string? userId = null)
{
    public const int MaxRepairs = 3;

    public string Session => session;

    public PortalCard Card => card;

    public Guid OrgId => orgId;

    public Guid ConnectionId => connectionId;

    public Guid? RunId => runId;

    /// <summary>The person at work, when it is not a flow.</summary>
    public string? UserId => userId;

    /// <summary>How many elements the model found again in this visit. A page all changed is for a person, not for guesses one after the other.</summary>
    public int Repairs { get; set; }

    public int Actions { get; private set; }

    public Task<PortalBrowserReply> ActAsync(PortalBrowserAction action, CancellationToken ct)
    {
        Actions++;
        return browser.ActAsync(session, action, ct);
    }

    public Task CloseAsync() => browser.CloseAsync(session);

    public static string ReasonOf(PortalBrowserReply reply) => reply.Error switch
    {
        PortalBrowserErrors.Captcha => PortalReasons.Captcha,
        PortalBrowserErrors.Refused => PortalReasons.SiteRefused,
        PortalBrowserErrors.SiteDown => PortalReasons.SiteDown,
        PortalBrowserErrors.HostNotAllowed or PortalBrowserErrors.SecretNotAllowed => PortalReasons.AddressNotApproved,
        PortalBrowserErrors.DownloadRejected => PortalReasons.FileRejected,
        PortalBrowserErrors.Busy => PortalReasons.BrowserBusy,
        PortalBrowserErrors.SessionGone or PortalBrowserErrors.BrowserFailed => PortalReasons.BrowserFailed,
        _ => PortalReasons.PageChanged,
    };
}

/// <summary>The values a step may type. The secrets are apart, so that no text of a card can name them.</summary>
internal sealed record PortalValues(IReadOnlyDictionary<string, string> Plain, PortalSecrets? Secrets = null, string? Code = null)
{
    public static PortalValues None { get; } = new(new Dictionary<string, string>());

    public override string ToString() => nameof(PortalValues);
}

internal sealed record PortalStepsResult(string? Problem, IReadOnlyList<PortalStepReading> Readings, IReadOnlyList<PortalFile> Files)
{
    public override string ToString() => $"{nameof(PortalStepsResult)} {Problem ?? "ok"}";
}

internal sealed record PortalStepReading(string Name, string? Text, IReadOnlyList<IReadOnlyList<string>>? Rows);
