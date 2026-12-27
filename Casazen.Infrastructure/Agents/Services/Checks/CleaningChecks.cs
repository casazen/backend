using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Infrastructure.Agents.Tools;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Checks;

/// <summary>A control on the cleaning after a stay: it reads the request of the supplier, never what an agent says it did.</summary>
public abstract class CleaningCheck(CleaningDesk desk) : IAgentGoalCheck
{
    public abstract string Code { get; }

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var look = context.IsTrial ? CleaningLook.OfATrial(context.Subject.Job() is not null, context.Subject.OnlyObserved, context.Subject.LateAt) : CleaningLook.AsItIs;
        if (context.Subject.BookingId is not { } bookingId || await desk.OpenAsync(context.OrgId, bookingId, null, look, ct) is not { } dossier)
            return AgentCheckResult.No(BookingCleaningAssignRules.BookingNotFound);

        var verdict = await JudgeAsync(dossier, context, ct);
        return verdict.Passed switch
        {
            true => AgentCheckResult.Yes(verdict.Code) with { Evidence = CleaningDesk.Evidence(dossier.Case) },
            // In a trial the request was never sent: that nobody accepted it says nothing against the flow. What a job that is closed left undone stays so whatever the flow does,
            // and so does what the flow finds before it did anything about it.
            false when !context.DryRun || (look.SeesTheRequestsOfThen && !context.WorkedOnAJob) || verdict.Code is CleaningCaseCodes.PhotosMissing or CleaningCaseCodes.ListOpen =>
                AgentCheckResult.No(verdict.Code) with { Evidence = CleaningDesk.Evidence(dossier.Case) },
            _ => AgentCheckResult.NotYet(verdict.Code) with { LookAgainAt = CleaningCaseRules.ChangesAt(dossier.Case, dossier.Now, dossier.ProofAskedAt) },
        };
    }

    protected abstract Task<CleaningVerdict> JudgeAsync(CleaningDossier dossier, AgentCheckContext context, CancellationToken ct);
}

public sealed class CleaningAcceptedCheck(CleaningDesk desk) : CleaningCheck(desk)
{
    public const string Name = "cleaning.accepted";

    public override string Code => Name;

    protected override Task<CleaningVerdict> JudgeAsync(CleaningDossier dossier, AgentCheckContext context, CancellationToken ct) =>
        Task.FromResult(CleaningCaseRules.AcceptedOf(dossier.Case, dossier.Now, dossier.AllowsPrice(context.MaxAmount, context.Currency)));
}

public sealed class CleaningCompletedCheck(CleaningDesk desk) : CleaningCheck(desk)
{
    public const string Name = "cleaning.completed";

    public override string Code => Name;

    protected override Task<CleaningVerdict> JudgeAsync(CleaningDossier dossier, AgentCheckContext context, CancellationToken ct) =>
        Task.FromResult(CleaningCaseRules.CompletedOf(dossier.Case, dossier.Now, dossier.ProofAskedAt));
}

public sealed class CleaningPhotosPresentCheck(CleaningDesk desk) : CleaningCheck(desk)
{
    public const string Name = "cleaning.photosPresent";

    public override string Code => Name;

    // The name the flows already list says photos and stands for all the supplier left: a job closed with points of its list not done does not pass either.
    protected override Task<CleaningVerdict> JudgeAsync(CleaningDossier dossier, AgentCheckContext context, CancellationToken ct) =>
        Task.FromResult(dossier.Proof);
}

/// <summary>
/// Not a goal: the question a flow asks when the job was closed without its photos or with points of its list not done, which the platform no longer takes. One name for both,
/// so that the flows written before the list was looked at ask about it too.
/// </summary>
public sealed class CleaningPhotosMissingCheck(CleaningDesk desk) : CleaningCheck(desk)
{
    public const string Name = CleaningCaseCodes.PhotosMissing;

    public override string Code => Name;

    protected override Task<CleaningVerdict> JudgeAsync(CleaningDossier dossier, AgentCheckContext context, CancellationToken ct) =>
        Task.FromResult(dossier.Proof.Code is CleaningCaseCodes.PhotosMissing or CleaningCaseCodes.ListOpen ? new CleaningVerdict(true, Name) : new CleaningVerdict(null, AgentReasons.CheckPending));
}

/// <summary>Not a goal: the question a flow asks when the arrival gets near and nobody has the job.</summary>
public sealed class CleaningAtRiskCheck(CleaningDesk desk, IOptions<AgentEngineOptions> options) : CleaningCheck(desk)
{
    public const string Name = "cleaning.at_risk";

    public override string Code => Name;

    protected override Task<CleaningVerdict> JudgeAsync(CleaningDossier dossier, AgentCheckContext context, CancellationToken ct)
    {
        var due = dossier.Case.Window.NextArrivalUtc - CleaningCaseRules.ArrivalMargin ?? context.Deadline;
        var atRisk = CleaningCaseRules.IsAtRisk(dossier.Case, dossier.Now, due, TimeSpan.FromHours(options.Value.DeadlineRiskHours), dossier.ProofAskedAt);
        return Task.FromResult(new CleaningVerdict(atRisk ? true : null, atRisk ? Name : AgentReasons.CheckPending));
    }
}

/// <summary>The guests who arrive know the house is ready, or there is nobody to tell and no way to do it.</summary>
public sealed class GuestsInformedCheck(CleaningDesk desk, IHouseNoticeSender notices, IAgentReachReader reaches) : CleaningCheck(desk)
{
    public const string Name = "guests.informed";

    public override string Code => Name;

    protected override async Task<CleaningVerdict> JudgeAsync(CleaningDossier dossier, AgentCheckContext context, CancellationToken ct)
    {
        if (dossier.ArrivesSameDay is not { } next)
            return new CleaningVerdict(true, CleaningToolCodes.NobodyArrives);
        if (dossier.History.WasTold(GuestHouseNoticeTool.Name, GuestHouseNoticeTool.AgentWord(HouseNotice.Ready)))
            return new CleaningVerdict(true, CleaningToolCodes.Informed);
        if (dossier.History.RefusedTools.Contains(GuestHouseNoticeTool.Name))
            return new CleaningVerdict(true, CleaningToolCodes.PersonWillTell);
        if (await reaches.ReachAsync(context.OrgId, context.UserId, ct) is { } reach && !await notices.CanReachAsync(reach.Scope, next, ct))
            return new CleaningVerdict(true, CleaningToolCodes.NoChannel);
        return dossier.IsReady ? new CleaningVerdict(false, CleaningToolCodes.NotInformed) : new CleaningVerdict(null, AgentReasons.CheckPending);
    }
}
