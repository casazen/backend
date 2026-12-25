using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email;
using Casazen.Tests.Integration.Agents.Consumption;
using Casazen.Tests.Integration.ServiceRequests;
using Casazen.Tests.Unit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Casazen.Tests.Integration.Agents;

/// <summary>The real application with the engine on, a clock that jumps and a model that follows the instructions by rule. Nothing leaves it.</summary>
public class CleaningSimulationFactory : CasazenWebApplicationFactory
{
    public CleaningSimulationFactory()
    {
        CheckOutDay = QuietDay();
        Clock = new FakeTimeProvider(At(-2, 10));
    }

    /// <summary>The day the guests leave, the same for every case: each has its own organization.</summary>
    public DateOnly CheckOutDay { get; }

    public FakeTimeProvider Clock { get; }

    internal CleaningPolicyModel Model { get; } = new();

    internal AiMeter Meter { get; } = new();

    internal InterventionNotificationRecorder Notifications { get; } = new();

    public DateTime At(int day, int hour, int minute = 0) => RomeCalendar.ToUtc(CheckOutDay.AddDays(day), new TimeOnly(hour, minute), RomeCalendar.TimeZone);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new[]
        {
            FeatureFlags.AgentEngine, FeatureFlags.DashboardCleaningAssign, FeatureFlags.InterventionPayer, FeatureFlags.MarketplaceQuoteRequest, FeatureFlags.Routines,
            FeatureFlags.SupplierRequestAutoCancel,
        }.ToDictionary(flag => $"Features:{flag}", _ => (string?)"true")));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<IAgentModel>();
            services.AddSingleton<IAgentModel>(Model);
            services.RemoveAll<IEmailQueue>();
            services.AddSingleton<IEmailQueue>(Notifications);
            services.RemoveAll<IPushNotificationService>();
            services.AddSingleton<IPushNotificationService>(Notifications);
        });
        Meter.Place(builder);
    }

    // Two weeks ahead, away from the night the clocks change: the hours of a case are counted on one offset.
    private static DateOnly QuietDay()
    {
        var day = TimeProvider.System.TodayInRomeAsDateOnly().AddDays(14);
        TimeSpan OffsetOn(DateOnly date) => RomeCalendar.TimeZone.GetUtcOffset(date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified));
        while (OffsetOn(day.AddDays(-7)) != OffsetOn(day.AddDays(7)))
            day = day.AddDays(1);
        return day;
    }
}
