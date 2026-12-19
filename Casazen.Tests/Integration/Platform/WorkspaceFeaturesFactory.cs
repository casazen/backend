using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Casazen.Tests.Integration;

public class WorkspaceFeaturesFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:UnifiedNavigation"] = "true",
            ["Features:PlannerCompact"] = "true",
            ["Features:BookingWorkspace"] = "true",
            ["Features:StayJourney"] = "true",
            ["Features:CheckinQueue"] = "true",
            ["Features:OwnerBookingNet"] = "true",
            ["Features:PropertyAccessFields"] = "true",
            ["Features:GuestPortal"] = "true",
            ["Features:LongRentInternal"] = "true",
            ["Features:AgencyTier"] = "true",
            ["Features:CheckInIdentityVerification"] = "true",
            ["Features:DashboardQueues"] = "true",
            ["Features:InboxTwoColumns"] = "true",
            ["Features:BookingGuestSlots"] = "true",
            ["Features:PlannerDragMove"] = "true",
        }));
    }
}
