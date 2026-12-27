using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.SupplierPayments;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Leaves the payment of every finished job of the case ready for the person, one line of the history for each. It moves no money and asks no model.</summary>
public sealed class SupplierPaymentWork(SupplierPaymentJobs jobs, IAgentToolRunner runner, IAgentToolCatalog catalog, IAgentReachReader reaches) : IAgentBuiltinWork
{
    public const string Name = AgentBuiltinKeys.SupplierPayment;

    private sealed record Notes(HashSet<Guid> Done);

    public string Target => Name;

    public string Meaning =>
        "when the work of a supplier is finished, leaves the person one thing to do: the amount to pay, how the work was left (photos, list, hours) and the page where they pay. It never pays; it does "
        + "nothing when the payment starts by itself or is already done. Put it after a check on supplier.work_checked";

    public IReadOnlyList<string> Tools { get; } = [SupplierPaymentPrepareTool.Name];

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (await reaches.ReachAsync(context.OrgId, context.UserId, ct) is not { } reach)
            return AgentStepResult.ToPerson(AgentReasons.OwnerNoAccess);

        var notes = AgentJson.Read<Notes>(context.Memory.Note) ?? new Notes([]);
        // The ones a person has to look after first come last: they stop the case, and the others are ready by then.
        var left = (await jobs.FinishedAsync(reach.Scope, context.Subject, context.Limits.PropertyIds, context.DryRun, ct))
            .Where(job => !notes.Done.Contains(job.ServiceRequestId))
            .OrderBy(job => job.Standing == SupplierPaymentStanding.AmountToConfirm || (job.Standing == SupplierPaymentStanding.ToPay && !job.IsReady)
                            || (job.Standing == SupplierPaymentStanding.StartsByItself && !job.Proof.IsInOrder))
            .ToList();
        if (left.Count == 0)
            return new AgentStepResult(AgentStepProgress.Completed, AgentStepOutcome.Skipped, SupplierPaymentCodes.NotFinished);

        var job = left[0];
        var input = AgentJson.ToElement(new { serviceRequestId = job.ServiceRequestId });
        var result = await runner.RunAsync(
            SupplierPaymentPrepareTool.Name,
            new AgentToolCall(context.OrgId, context.UserId, context.RunId, context.IdempotencyKey, input, context.DryRun).About(context.Subject),
            context.Limits with { AllowedTools = [SupplierPaymentPrepareTool.Name] },
            ct);

        if (context.DryRun && IsReady(result))
            context.Recorder?.Add(new AgentTrialWrite(context.Subject.Id, context.Step.Key, SupplierPaymentPrepareTool.Name, input, result.Confirmation));
        if (result.Outcome != AgentStepOutcome.Failed)
        {
            notes.Done.Add(job.ServiceRequestId);
            context.Memory.Note = AgentJson.Serialize(notes);
        }

        return StepOf(result, isLast: left.Count == 1) with
        {
            Tool = SupplierPaymentPrepareTool.Name,
            ToolVersion = catalog.Find(SupplierPaymentPrepareTool.Name)?.Descriptor.Version,
            Input = input,
            Output = result.Output,
            Facts = result.Confirmation?.Facts ?? new Dictionary<string, string>(),
            Evidence = result.Evidence ?? [],
        };
    }

    private static bool IsReady(AgentToolResult result) => result.ReasonCode is SupplierPaymentCodes.Ready or SupplierPaymentCodes.ReadyToLook;

    private static AgentStepResult StepOf(AgentToolResult result, bool isLast)
    {
        var progress = isLast ? AgentStepProgress.Completed : AgentStepProgress.Again;
        return result switch
        {
            _ when IsReady(result) => new AgentStepResult(progress, AgentStepOutcome.Ok, result.ReasonCode),
            // The money leaves in a short time: only a person can stop it, by complaining about the work.
            { ReasonCode: SupplierPaymentCodes.StartsByItselfToLook } or { Outcome: AgentStepOutcome.Rejected, ReasonCode: not SupplierPaymentCodes.Disputed } => AgentStepResult.ToPerson(result.ReasonCode),
            { Outcome: AgentStepOutcome.Ok } or { ReasonCode: SupplierPaymentCodes.Disputed } => new AgentStepResult(progress, AgentStepOutcome.Skipped, result.ReasonCode),
            _ => AgentStepResult.Fail(result.ReasonCode, transient: true),
        };
    }
}
