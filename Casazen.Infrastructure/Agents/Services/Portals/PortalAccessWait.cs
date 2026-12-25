using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Utilities;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Portals;

public sealed record PortalAsked(Guid ConnectionId, IReadOnlyDictionary<string, string> Facts);

/// <summary>
/// What a step does when a site wants a person: it waits for that person, and whoever signs in, from any page, lets every flow that waits for the same site go on.
/// </summary>
public sealed class PortalAccessWait(PortalStore store, PortalWaits waits, IOptionsMonitor<PortalOptions> options)
{
    public const string Enter = "enter";

    public const string Later = "later";

    public const string AccessInput = "portalAccess";

    public const string CodeInput = "portalCode";

    public const string PasswordInput = "portalPassword";

    // How often a flow that waits for the access asked by another one looks whether that one gave up.
    private static readonly TimeSpan SharedCheck = TimeSpan.FromHours(6);

    private static readonly TimeOnly Morning = new(9, 0);

    public static bool IsNeededFor(string code) => code == PortalReasons.CodeAwaited || PortalReasons.IsAccess(code) || PortalReasons.IsRefusal(code);

    /// <summary>The answers after which the site is not tried yet; null when it is time to try it again.</summary>
    public async Task<AgentStepResult?> AfterAsync(AgentStepContext context, PortalAsked asked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(asked);
        return context.Answer switch
        {
            { Kind: AgentWaitKind.PersonalAccess, Option: Later } => Postpone(context, asked),
            // The code did not arrive by itself. The page still waits for it: signing in again would only send another one.
            { Code: PortalReasons.CodeAwaited, Option: AgentAnswerOptions.Time } => await AskAsync(context, asked, PortalReasons.CodeNeeded, ct),
            _ => null,
        };
    }

    public async Task<AgentStepResult> OpenAsync(AgentStepContext context, PortalAsked asked, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(asked);
        if (code != PortalReasons.CodeAwaited)
            return await AskAsync(context, asked, code, ct);

        return AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Event, code)
        {
            EventType = PortalWaits.EventType,
            EventEntityId = asked.ConnectionId,
            WakeAt = context.Now.AddMinutes(options.CurrentValue.CodeAwaitMinutes),
        }) with
        { Facts = asked.Facts };
    }

    private async Task<AgentStepResult> AskAsync(AgentStepContext context, PortalAsked asked, string code, CancellationToken ct)
    {
        // One access is enough for everybody: only the first flow asks for it.
        if (await waits.IsAskedAsync(context.OrgId, asked.ConnectionId, context.RunId, ct))
        {
            return AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Event, PortalReasons.AccessShared)
            {
                EventType = PortalWaits.EventType,
                EventEntityId = asked.ConnectionId,
                WakeAt = context.Now + SharedCheck,
            }) with
            { Facts = asked.Facts };
        }

        // The question rings for the owner of the flow. The access can be of somebody else.
        if (await store.FindAsync(context.OrgId, asked.ConnectionId, ct) is { HolderUserId: { } holder } && holder != context.UserId)
        {
            await store.RingAsync(
                context.OrgId, holder, PortalNotificationTypes.AccessNeeded, asked.ConnectionId,
                string.Create(CultureInfo.InvariantCulture, $"portal-asked:{asked.ConnectionId:N}:{context.RunId:N}:{context.Number}"), ct);
        }

        var kind = code == PortalReasons.CodeNeeded ? CodeInput : PortalReasons.IsRefusal(code) ? PasswordInput : AccessInput;
        return AgentStepResult.Suspend(
            new AgentWaitRequest(AgentWaitKind.PersonalAccess, code)
            {
                EventType = PortalWaits.EventType,
                EventEntityId = asked.ConnectionId,
                Question = new AgentQuestion(code, asked.Facts, [new AgentQuestionOption(Enter, Primary: true), new AgentQuestionOption(Later)])
                {
                    Input = new AgentQuestionInput(kind, AgentJson.ToElement(new { connectionId = asked.ConnectionId })),
                },
            },
            AgentStepOutcome.NeedsConfirmation) with
        { Facts = asked.Facts };
    }

    // Whoever signs in before then wakes it all the same.
    private static AgentStepResult Postpone(AgentStepContext context, PortalAsked asked) =>
        AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Time, PortalReasons.AccessPostponed)
        {
            EventType = PortalWaits.EventType,
            EventEntityId = asked.ConnectionId,
            WakeAt = RomeCalendar.ToUtc(RomeCalendar.DateInRome(context.Now).AddDays(1), Morning),
        }) with
        { Facts = asked.Facts };
}
