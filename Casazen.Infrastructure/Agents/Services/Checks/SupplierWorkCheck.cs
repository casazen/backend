using Casazen.Core.Agents.Contracts;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services.Checks;

/// <summary>What a supplier left of the finished work is all there: the photos, the points of the list, the hour. Rules only: whether the photos show a clean house is for a person or an agent.</summary>
public sealed class SupplierWorkCheck(SupplierPaymentJobs jobs, ISupplierPaymentTodos payments, IAgentReachReader reaches) : IAgentGoalCheck
{
    public const string Name = "supplier.work_checked";

    public string Code => Name;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (await reaches.ReachAsync(context.OrgId, context.UserId, ct) is not { } reach)
            return AgentCheckResult.No(AgentReasons.OwnerNoAccess);

        var finished = await jobs.FinishedAsync(reach.Scope, context.Subject, context.PropertyIds, context.DryRun, ct);
        if (finished.Count == 0)
            return AgentCheckResult.NotYet(SupplierPaymentCodes.NotFinished);

        var toLook = finished.Where(job => !job.Proof.IsInOrder).ToList();
        var shown = toLook.Count > 0 ? toLook : finished;
        var words = new List<string>();
        foreach (var job in shown)
            words.Add((await payments.DescribeAsync(job, ct)).Proof);

        return (toLook.Count > 0 ? AgentCheckResult.No(SupplierPaymentCodes.WorkToLook) : AgentCheckResult.Yes(SupplierPaymentCodes.WorkInOrder)) with
        {
            Evidence = [.. shown.SelectMany(job => SupplierPaymentPrepareTool.Evidence(job.ServiceRequestId))],
            Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["proof"] = string.Join("; ", words) },
        };
    }
}
