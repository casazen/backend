using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Builtins;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Regulatory.External;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>Asks one of the jobs CasaZen already does to do its work now, on the case of the flow. Each one keeps its own rules, and does nothing twice.</summary>
public sealed class BuiltinStepExecutor(
    AppDbContext db,
    IAgentAccess access,
    IHostAutomationService automations,
    ICleaningAutomationService cleanings,
    IScheduledMessageService messages,
    AlloggiatiAccountReceipts receipts,
    IFeatureFlags featureFlags,
    IEnumerable<IAgentBuiltinWork> works) : IAgentStepExecutor
{
    private const string RefusedByPortal = "alloggiati_authentication_failed";

    private static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(2);

    public AgentStepKind Kind => AgentStepKind.Builtin;

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var key = context.Step.Target;
        if (key is null || !AgentBuiltinKeys.Steps.Contains(key))
            return AgentStepResult.ToPerson(AgentReasons.ExecutorMissing);
        if (works.FirstOrDefault(work => work.Target == key) is { } work)
            return await work.ExecuteAsync(context, ct);
        if (!IsOn(key))
            return AgentStepResult.ToPerson(AgentRoutineReasons.BuiltinOff);
        if (!await access.CanAsync(context.OrgId, context.UserId, PermissionOf(key), context.Subject.PropertyId, ct))
            return AgentStepResult.ToPerson(AgentRoutineReasons.BuiltinOwnerNoPermission);
        if (key == AgentBuiltinKeys.AlloggiatiReceipts)
            return await ReceiptsAsync(context, ct);
        if (context.Subject.BookingId is not { } bookingId)
            return Skipped(AgentRoutineReasons.BuiltinNotForCase);

        return key switch
        {
            AgentBuiltinKeys.UsualCleaning => await CleaningAsync(context, bookingId, ct),
            AgentBuiltinKeys.ScheduledMessages => await MessagesAsync(context, bookingId, ct),
            _ => await AutomationAsync(context, AgentBuiltins.KindOf(key)!.Value, bookingId, ct),
        };
    }

    private bool IsOn(string key) => key switch
    {
        AgentBuiltinKeys.AlloggiatiReceipts => receipts.Enabled,
        AgentBuiltinKeys.UsualCleaning => featureFlags.IsEnabled(FeatureFlags.Routines),
        AgentBuiltinKeys.ScheduledMessages => featureFlags.IsEnabled(FeatureFlags.Routines) && featureFlags.IsEnabled(FeatureFlags.ScheduledMessages),
        _ => featureFlags.IsEnabled(FeatureFlags.DashboardTodayCards),
    };

    private static string PermissionOf(string key) => key switch
    {
        AgentBuiltinKeys.AlloggiatiReceipts => HostPermissions.AlloggiatiSubmit,
        AgentBuiltinKeys.UsualCleaning => HostPermissions.ServiceRequestWrite,
        AgentBuiltinKeys.Balances => "payment.write",
        AgentBuiltinKeys.GuestDocuments => HostPermissions.GuestManage,
        AgentBuiltinKeys.BookingRequests => "booking.write",
        _ => "property.write",
    };

    private async Task<AgentStepResult> CleaningAsync(AgentStepContext context, Guid bookingId, CancellationToken ct)
    {
        var (outcome, code) = (CleaningAutomationOutcome.Failed, (string?)null);
        if (context.DryRun)
        {
            var preview = await cleanings.PreviewForStayAsync(context.OrgId, bookingId, ct);
            (outcome, code) = (preview.Outcome, preview.Code);
        }
        else
        {
            var result = await cleanings.CreateForStayAsync(context.OrgId, bookingId, ct);
            (outcome, code) = (result.Outcome, result.Code);
        }

        return outcome switch
        {
            CleaningAutomationOutcome.Created => AgentStepResult.Done(context.DryRun ? AgentRoutineReasons.BuiltinSimulated : AgentRoutineReasons.BuiltinDone),
            CleaningAutomationOutcome.AlreadyCreated or CleaningAutomationOutcome.AlreadyPlanned => Skipped(AgentRoutineReasons.OfBuiltin("already_done")),
            CleaningAutomationOutcome.StayNotActive => Skipped(AgentRoutineReasons.BuiltinNotForCase),
            CleaningAutomationOutcome.NotConfigured => AgentStepResult.Fail(AgentRoutineReasons.OfBuiltin("not_configured")),
            CleaningAutomationOutcome.ModuleOff => AgentStepResult.ToPerson(AgentRoutineReasons.BuiltinOff),
            _ => AgentStepResult.Fail(code is null ? AgentRoutineReasons.BuiltinFailed : AgentRoutineReasons.OfBuiltin(code)),
        };
    }

    private async Task<AgentStepResult> MessagesAsync(AgentStepContext context, Guid bookingId, CancellationToken ct)
    {
        if (context.DryRun)
            return AgentStepResult.Done(AgentRoutineReasons.BuiltinSimulated);

        await messages.PlanBookingAsync(bookingId, ct);
        return AgentStepResult.Done(AgentRoutineReasons.BuiltinDone);
    }

    private async Task<AgentStepResult> ReceiptsAsync(AgentStepContext context, CancellationToken ct)
    {
        if (context.Subject.PropertyId is not { } property
            || await db.PropertyQuesturaCredentials.AsNoTracking().Where(c => c.OrgId == context.OrgId && c.PropertyId == property).Select(c => (Guid?)c.AccountKey).FirstOrDefaultAsync(ct) is not { } account)
            return Skipped(AgentRoutineReasons.BuiltinNotForCase);
        if (context.DryRun)
            return AgentStepResult.Done(AgentRoutineReasons.BuiltinSimulated);

        try
        {
            return await receipts.DownloadAsync(new AlloggiatiAccountTarget(context.OrgId, account), ct) > 0
                ? AgentStepResult.Done(AgentRoutineReasons.BuiltinDone)
                : Skipped(AgentRoutineReasons.OfBuiltin("nothing_new"));
        }
        catch (InvalidDataException error) when (error.Message == RefusedByPortal)
        {
            return AgentStepResult.Fail(AgentBuiltins.CredentialsRefused);
        }
    }

    private async Task<AgentStepResult> AutomationAsync(AgentStepContext context, HostAutomationKind kind, Guid bookingId, CancellationToken ct)
    {
        if (context.DryRun)
        {
            return (await automations.ListAsync(context.OrgId, ct)).Any(view => view.Settings.Kind == kind && view.Settings.Enabled)
                ? AgentStepResult.Done(AgentRoutineReasons.BuiltinSimulated)
                : AgentStepResult.ToPerson(AgentRoutineReasons.BuiltinOff);
        }

        HostAutomationRunResult result;
        try
        {
            result = await automations.RunAsync(context.OrgId, kind, bookingId, send: false, context.UserId, ct);
        }
        catch (DomainConflictException off) when (off.Code == HostAutomationCodes.NotActive)
        {
            return AgentStepResult.ToPerson(AgentRoutineReasons.BuiltinOff);
        }
        catch (NotFoundException)
        {
            return Skipped(AgentRoutineReasons.BuiltinNotForCase);
        }

        return result.Outcome switch
        {
            HostAutomationOutcome.Sent or HostAutomationOutcome.Prepared or HostAutomationOutcome.Accepted => AgentStepResult.Done(AgentRoutineReasons.OfBuiltin(AgentJsonNames.Camel(result.Outcome.ToString()))),
            HostAutomationOutcome.Failed => AgentStepResult.Fail(AgentRoutineReasons.OfBuiltin(result.Code)),
            HostAutomationOutcome.Running => AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Time, AgentRoutineReasons.OfBuiltin(HostAutomationCodes.InProgress)) { WakeAt = context.Now + LookAgain }),
            HostAutomationOutcome.LeftToHost => Skipped(AgentRoutineReasons.OfBuiltin("left_to_host")),
            _ => Skipped(AgentRoutineReasons.OfBuiltin(result.Code)),
        };
    }

    private static AgentStepResult Skipped(string code) => new(AgentStepProgress.Completed, AgentStepOutcome.Skipped, code);
}
