using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record SupplierPaymentPrepareInput(Guid ServiceRequestId);

/// <summary>
/// Leaves «Pronto da pagare» to the person, with the amount and how the work was left. It never pays: no charge, no session and no call to the payment service. The person pays from the page
/// of the job, as always.
/// </summary>
public sealed class SupplierPaymentPrepareTool(ISupplierPaymentTodos payments, AgentToolReach reach) : AgentTool<SupplierPaymentPrepareInput>
{
    public const string Name = "supplier.payment.prepare";

    public const string EvidenceKind = "payment";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ReversibleWrite, HostPermissions.ServiceRequestWrite, null,
        """
        {
          "type": "object",
          "properties": {
            "serviceRequestId": { "type": "string", "format": "uuid", "description": "The finished job, as supplier.requests shows it." }
          },
          "required": ["serviceRequestId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Gets the payment of a finished job ready: checks photos, list and hours, and leaves the person one thing to do with the amount and the outcome. It never pays: the person does. "
        + "When the payment starts by itself or is already done it does nothing and says so.");

    public static IReadOnlyList<AgentEvidence> Evidence(Guid serviceRequestId) => [new(EvidenceKind, $"/app/short-rent/interventions/{serviceRequestId:D}")];

    protected override async Task<AgentToolResult> ExecuteAsync(SupplierPaymentPrepareInput input, AgentToolCall call, CancellationToken ct)
    {
        var houses = await reach.OfAsync(call, ct);
        if (await payments.ReadAsync(houses.Host, input.ServiceRequestId, ct) is not { } job || !houses.Contains(job.PropertyId))
            return Refused(SupplierPaymentCodes.NotFound);

        if (IsTrial(call))
            job = job.WhenFinished(call.LateAt);

        var words = await payments.DescribeAsync(job, ct);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["who"] = job.SupplierName, ["proof"] = words.Proof };
        if (words.Amount is { } amount)
            facts["amount"] = amount;

        var code = CodeOf(job);
        var result = (IsRefusal(code) ? Refused(code, OutputOf(job, null)) : Done(OutputOf(job, null), code)) with
        {
            Confirmation = new AgentConfirmationRequest(Name, job.Amount, job.Currency, facts, null),
            Evidence = Evidence(job.ServiceRequestId),
        };
        return call.DryRun || !job.IsReady ? result : result with { Output = AgentJson.ToElement(OutputOf(job, await payments.RaiseAsync(job, ct))) };
    }

    private static object OutputOf(SupplierPaymentCase job, Guid? activityId) => new
    {
        serviceRequestId = job.ServiceRequestId,
        activityId,
        amount = job.Amount,
        currency = job.Currency,
        workInOrder = job.Proof.IsInOrder,
    };

    private static string CodeOf(SupplierPaymentCase job) => job.Standing switch
    {
        SupplierPaymentStanding.ToPay when !job.IsReady => SupplierPaymentCodes.NoAmount,
        SupplierPaymentStanding.ToPay => job.Proof.IsInOrder ? SupplierPaymentCodes.Ready : SupplierPaymentCodes.ReadyToLook,
        SupplierPaymentStanding.StartsByItself => job.Proof.IsInOrder ? SupplierPaymentCodes.StartsByItself : SupplierPaymentCodes.StartsByItselfToLook,
        SupplierPaymentStanding.UnderWay => SupplierPaymentCodes.UnderWay,
        SupplierPaymentStanding.Paid => SupplierPaymentCodes.Paid,
        SupplierPaymentStanding.GivenBack => SupplierPaymentCodes.GivenBack,
        SupplierPaymentStanding.Disputed => SupplierPaymentCodes.Disputed,
        SupplierPaymentStanding.AmountToConfirm => SupplierPaymentCodes.AmountToConfirm,
        SupplierPaymentStanding.NotFinished => SupplierPaymentCodes.NotFinished,
        _ => throw new ArgumentOutOfRangeException(nameof(job), job.Standing, "A payment the agents have no word for."),
    };

    // A payment that needs nobody is an answer; one the person has to look after first is a no.
    private static bool IsRefusal(string code) =>
        code is SupplierPaymentCodes.NoAmount or SupplierPaymentCodes.Disputed or SupplierPaymentCodes.AmountToConfirm or SupplierPaymentCodes.NotFinished;
}
