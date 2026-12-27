using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;

namespace Casazen.Core.Routines.Services;

/// <summary>Which starts of a routine a host can choose, and what a routine may do once started by one of them.</summary>
public static class RoutineEventCatalog
{
    private static readonly HashSet<RoutineEventType> Cases =
    [
        RoutineEventType.SupplierJobAgreed,
        RoutineEventType.SupplierJobDeclined,
        RoutineEventType.SupplierQuoteReceived,
        RoutineEventType.CleaningOverdue,
        RoutineEventType.ExtraRequested,
        RoutineEventType.LateCheckoutConfirmed,
    ];

    public static bool IsCase(RoutineEventType type) => Cases.Contains(type);

    // Nothing writes the weekly event yet. Nothing writes the arrival of an Alloggiati receipt either: the receipts are read from the portal once a day, account by
    // account, and a routine or a flow that waited for that event would never start.
    public static bool IsAvailable(RoutineEventType type, IFeatureFlags featureFlags)
    {
        ArgumentNullException.ThrowIfNull(featureFlags);

        return type is not (RoutineEventType.WeeklyRecurrence or RoutineEventType.AlloggiatiReceiptArrived) && (!IsCase(type) || featureFlags.IsEnabled(FeatureFlags.RoutineCases));
    }

    // The booking of a late cleaning is the one of the guest who has left: a step that writes to the guest would reach the wrong person.
    public static bool Allows(RoutineEventType type, RoutineActionType action) =>
        type != RoutineEventType.CleaningOverdue
        || action is not (RoutineActionType.MessageToGuest or RoutineActionType.SendAccessCode or RoutineActionType.RequestReview);
}
