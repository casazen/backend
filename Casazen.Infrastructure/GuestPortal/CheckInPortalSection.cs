using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.GuestPortal;

public sealed class CheckInPortalSection(IFeatureFlags flags, TimeProvider clock) : IGuestPortalSection
{
    public string Key => GuestPortalSectionKeys.CheckIn;

    public int Order => 20;

    public Task<GuestPortalSectionStatus?> GetStateAsync(PortalContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(State(flags, clock, context));

    internal static GuestPortalSectionStatus? State(IFeatureFlags flags, TimeProvider clock, PortalContext context)
    {
        if (!flags.IsEnabled(FeatureFlags.GuestPortalRedesign))
            return null;
        if (context.IdentityRequested)
            return new(GuestPortalSectionState.Attention, 1);
        if (context.CheckInCompleted)
            return new(GuestPortalSectionState.Done);
        var open = context.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn &&
            context.CheckOutDate.Date > clock.TodayInRome();
        return open ? new(GuestPortalSectionState.Attention, 1) : null;
    }
}

public sealed class CheckInNextStep(IFeatureFlags flags, TimeProvider clock) : IGuestPortalNextStep
{
    public const string StartKey = "checkin.start";

    public const string IdentityKey = "checkin.identity";

    public int Priority => 200;

    public Task<GuestPortalStep?> GetAsync(PortalContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(CheckInPortalSection.State(flags, clock, context)?.State == GuestPortalSectionState.Attention
            ? new GuestPortalStep(context.IdentityRequested ? IdentityKey : StartKey, GuestPortalSectionKeys.CheckIn)
            : null);
}
