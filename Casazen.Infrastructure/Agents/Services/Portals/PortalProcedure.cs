using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>Follows the steps of a card. The card decides; the model is asked only where an element is, when the page is not the one the card knows.</summary>
public sealed class PortalProcedure(PortalPageRepair repair)
{
    private const int DefaultTimeoutSeconds = 15;

    private const int OptionalTimeoutMs = 1_000;

    private const string Went = "went";

    private const string Refused = "refused";

    internal async Task<PortalStepsResult> RunAsync(
        PortalVisit visit, IReadOnlyList<PortalStep> steps, PortalValues values, CancellationToken ct, IReadOnlyList<PortalLocator>? rejected = null, bool signingIn = false)
    {
        var readings = new List<PortalStepReading>();
        var files = new List<PortalFile>();
        PortalStepsResult Stop(string? problem) => new(problem, readings, files);

        foreach (var step in steps)
        {
            var action = Fill(step, values);
            var reply = await visit.ActAsync(action, ct);
            if (step.Optional && reply.Error is (PortalBrowserErrors.NotFound or PortalBrowserErrors.Ambiguous))
                continue;

            // Only an element that is not where it was. A click that sends is never aimed again by a guess.
            if (reply.Error is (PortalBrowserErrors.NotFound or PortalBrowserErrors.Ambiguous) && !step.Final && visit.Repairs < PortalVisit.MaxRepairs
                && await repair.FindAsync(visit, step, signingIn, ct) is { } found)
            {
                visit.Repairs++;
                reply = await visit.ActAsync(action with { Target = [found] }, ct);
            }

            // From here on the click may have gone through, whatever the answer says: only the proof can tell.
            if (step.Final && (reply.Ok || !NothingWasDone(reply)))
                return Stop(await WasRefusedAsync(visit, action, rejected ?? [], values, ct) ? PortalReasons.SubmitRejected : null);
            if (reply.Captcha || reply.Error == PortalBrowserErrors.Captcha)
                return Stop(PortalReasons.Captcha);
            if (!reply.Ok)
                return Stop(PortalVisit.ReasonOf(reply));

            if (reply.File is { } file)
                files.Add(file);
            if (step is { As: { } name, Do: PortalStepAction.Read or PortalStepAction.Table })
                readings.Add(new PortalStepReading(name, reply.Text, reply.Rows));

            if (step.Expect.Count > 0 && step.Do is not (PortalStepAction.Expect or PortalStepAction.Open))
            {
                var after = await visit.ActAsync(new PortalBrowserAction(PortalBrowserActions.Wait) { Expect = [new PortalExpectation(Went, action.Expect[0].Any)], TimeoutMs = action.TimeoutMs }, ct);
                if (after.Captcha)
                    return Stop(PortalReasons.Captcha);
                if (!after.Ok)
                    return Stop(PortalVisit.ReasonOf(after));
            }
        }

        return Stop(null);
    }

    /// <summary>Which of the signs of a card the page shows now, or why nobody can tell.</summary>
    internal static async Task<(string? Name, string? Problem)> LookForAsync(
        PortalVisit visit, IReadOnlyList<(string Name, IReadOnlyList<PortalLocator> Any)> signs, PortalValues values, CancellationToken ct)
    {
        var reply = await visit.ActAsync(
            new PortalBrowserAction(PortalBrowserActions.Wait)
            {
                Expect = [.. signs.Select(sign => new PortalExpectation(sign.Name, Filled(sign.Any, values)))],
                TimeoutMs = DefaultTimeoutSeconds * 1_000,
            },
            ct);
        if (reply.Captcha)
            return (null, PortalReasons.Captcha);
        return reply.Ok ? (reply.Matched, null) : (null, PortalVisit.ReasonOf(reply));
    }

    private static bool NothingWasDone(PortalBrowserReply reply) =>
        reply.Error is PortalBrowserErrors.NotFound or PortalBrowserErrors.Ambiguous or PortalBrowserErrors.InvalidAction or PortalBrowserErrors.Captcha or PortalBrowserErrors.SessionGone;

    private static async Task<bool> WasRefusedAsync(PortalVisit visit, PortalBrowserAction action, IReadOnlyList<PortalLocator> rejected, PortalValues values, CancellationToken ct)
    {
        var expected = new List<PortalExpectation> { new(Refused, Filled(rejected, values)) };
        if (action.Expect.Count > 0)
            expected.Add(new PortalExpectation(Went, action.Expect[0].Any));
        return (await visit.ActAsync(new PortalBrowserAction(PortalBrowserActions.Wait) { Expect = expected, TimeoutMs = action.TimeoutMs }, ct)).Matched == Refused;
    }

    private static IReadOnlyList<PortalLocator> Filled(IReadOnlyList<PortalLocator> locators, PortalValues values) =>
        [.. locators.Select(locator => locator with { Value = PortalTemplate.Fill(locator.Value, values.Plain), Name = locator.Name is null ? null : PortalTemplate.Fill(locator.Name, values.Plain) })];

    private static PortalBrowserAction Fill(PortalStep step, PortalValues values)
    {
        var timeout = step.Optional ? OptionalTimeoutMs : (step.TimeoutSeconds ?? DefaultTimeoutSeconds) * 1_000;
        return new PortalBrowserAction(KindOf(step.Do))
        {
            Url = step.Url is null ? null : PortalTemplate.FillAddress(step.Url, values.Plain),
            Target = Filled(step.Target, values),
            Value = step.Secret is { } secret ? SecretOf(secret, values) : step.Value is null ? null : PortalTemplate.Fill(step.Value, values.Plain),
            Secret = step.Secret switch
            {
                PortalSecret.UserName => PortalSecretKinds.User,
                PortalSecret.Password => PortalSecretKinds.Password,
                PortalSecret.Code => PortalSecretKinds.Code,
                _ => null,
            },
            Expect = step.Expect.Count > 0 ? [new PortalExpectation(Went, Filled(step.Expect, values))] : [],
            TimeoutMs = timeout,
            AcceptDialog = step.AcceptDialog,
            FileTypes = step.FileTypes,
        };
    }

    private static string SecretOf(PortalSecret secret, PortalValues values) => secret switch
    {
        PortalSecret.UserName => values.Secrets?.UserName,
        PortalSecret.Password => values.Secrets?.Password,
        _ => values.Code,
    } ?? throw new PortalInputMissingException(secret.ToString());

    private static string KindOf(PortalStepAction action) => action switch
    {
        PortalStepAction.Open => PortalBrowserActions.Open,
        PortalStepAction.Click => PortalBrowserActions.Click,
        PortalStepAction.Fill => PortalBrowserActions.Fill,
        PortalStepAction.Select => PortalBrowserActions.Select,
        PortalStepAction.Check => PortalBrowserActions.Check,
        PortalStepAction.Expect => PortalBrowserActions.Wait,
        PortalStepAction.Read => PortalBrowserActions.Read,
        PortalStepAction.Table => PortalBrowserActions.Table,
        PortalStepAction.Download => PortalBrowserActions.Download,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown step of a card"),
    };
}
