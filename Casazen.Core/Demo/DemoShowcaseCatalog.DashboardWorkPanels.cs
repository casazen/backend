using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoCleaningMoveTemplate> CleaningMoveExamples { get; } =
    [
        new("villa-lago", ServiceRequestStatus.PresoInCarico, Started: false, CanMove: true, Scenario.DashboardWorkPanels),
        new("villa-lago", ServiceRequestStatus.PresoInCarico, Started: true, CanMove: false, Scenario.DashboardWorkPanels),
    ];

    public static IReadOnlyList<DemoOwnerQuestionTemplate> OwnerQuestionExamples { get; } =
    [
        new("TEST Proprietario Lago", OwnerConversationTopic.Document, "Rinnovo: Polizza assicurativa TEST",
            "Ciao, il documento «Polizza assicurativa TEST» sta per scadere. Ci mandi quello nuovo in risposta a questo messaggio?", Scenario.DashboardWorkPanels),
    ];
}

public sealed record DemoCleaningMoveTemplate(string PropertyKey, ServiceRequestStatus Status, bool Started, bool CanMove, string Scenario);

public sealed record DemoOwnerQuestionTemplate(string Owner, OwnerConversationTopic Topic, string Subject, string Body, string Scenario);
