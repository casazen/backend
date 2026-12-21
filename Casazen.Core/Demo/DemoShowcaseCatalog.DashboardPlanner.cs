namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    // Features:DashboardPlanner (client only): the Cruscotto shows the week of the planner with each task on its stay. Villa Lago turns over today, the departure
    // leaves the cleaning to assign and the arrival of the afternoon still has the identity to verify. The other tasks reuse the stays of other scenarios.
    public static IReadOnlyList<DemoDashboardPlannerTaskTemplate> DashboardPlannerExamples { get; } =
    [
        new("villa-lago", "partenza-oggi-test", ServiceRequestKey: null, DayOffset: 0, DemoDashboardPlannerTask.CleaningToAssign, Scenario.DashboardPlanner),
        new("villa-lago", "arrivo-oggi-test", ServiceRequestKey: null, DayOffset: 0, DemoDashboardPlannerTask.IdentityToVerify, Scenario.DashboardPlanner),
        new("casa-trastevere", "checkin-arrivato", ServiceRequestKey: null, DayOffset: 2, DemoDashboardPlannerTask.BalanceToCollect, Scenario.DashboardPlanner),
        new("appartamento-brera", "richiesta-da-approvare-test", ServiceRequestKey: null, DayOffset: 2, DemoDashboardPlannerTask.ApprovalPending,
            Scenario.DashboardPlanner),
        new("villa-lago", "incassi-acconto", ServiceRequestKey: null, DayOffset: 3, DemoDashboardPlannerTask.AlloggiatiDue, Scenario.DashboardPlanner),
        new("villa-lago", BookingKey: null, "intervento-a-carico-proprietario", DayOffset: 0, DemoDashboardPlannerTask.Intervention, Scenario.DashboardPlanner),
    ];
}

public enum DemoDashboardPlannerTask
{
    CleaningToAssign,
    IdentityToVerify,
    BalanceToCollect,
    ApprovalPending,
    AlloggiatiDue,
    Intervention,
}

public sealed record DemoDashboardPlannerTaskTemplate(
    string PropertyKey, string? BookingKey, string? ServiceRequestKey, int DayOffset, DemoDashboardPlannerTask Task, string Scenario);
