using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Tests.Integration.Agents.Consumption;
using Casazen.Tests.Integration.ServiceRequests;
using Casazen.Tests.Unit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Stays;

[CollectionDefinition(Name)]
public sealed class StaySimulations : ICollectionFixture<StaySimulationFactory>
{
    public const string Name = "Agents that look after stays and guests";
}

/// <summary>The real application with the engine on, a clock that jumps and, in the place of the provider of the AI, an address that answers by rule. Nothing leaves it.</summary>
public class StaySimulationFactory : WorkspaceFeaturesFactory
{
    public StaySimulationFactory()
    {
        Today = QuietDay();
        Clock = new FakeTimeProvider(At(0, 10));
    }

    /// <summary>The day every case begins.</summary>
    public DateOnly Today { get; }

    public FakeTimeProvider Clock { get; }

    internal SimulatedProvider Provider { get; } = new();

    internal AiMeter Meter { get; } = new();

    internal InterventionNotificationRecorder Notifications { get; } = new();

    public DateTime At(int day, int hour, int minute = 0) => RomeCalendar.ToUtc(Today.AddDays(day), new TimeOnly(hour, minute), RomeCalendar.TimeZone);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentEngine}"] = "true",
            [$"Features:{FeatureFlags.GuestPortal}"] = "true",
            [$"Features:{FeatureFlags.Routines}"] = "true",
            [$"Features:{FeatureFlags.AiTokenCredit}"] = "true",
            // The AI of these workspaces is counted, as it is for whoever buys the module today.
            [$"Features:{FeatureFlags.PreviousOfferAiCredit}"] = "true",
            ["Billing:AiCredit:MonthlyTokens"] = "5000000",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<IEmailQueue>();
            services.AddSingleton<IEmailQueue>(Notifications);
            services.RemoveAll<IPushNotificationService>();
            services.AddSingleton<IPushNotificationService>(Notifications);

            var options = new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = "sk-test", Model = "simulated", OpenAiBaseUrl = "https://ai.example/v1" };
            var settings = new Mock<IAiRuntimeSettings>();
            settings.Setup(row => row.Peek()).Returns(options);
            settings.Setup(row => row.GetEffectiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(options);
            services.RemoveAll<IAiRuntimeSettings>();
            services.AddSingleton(settings.Object);
            services.AddHttpClient(DeepSeekAiProvider.LongCallHttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Shared(Provider));
        });
        Meter.Place(builder);
    }

    // Two weeks ahead, away from the night the clocks change: the hours of a case are counted on one offset.
    private static DateOnly QuietDay()
    {
        var day = TimeProvider.System.TodayInRomeAsDateOnly().AddDays(14);
        TimeSpan OffsetOn(DateOnly date) => RomeCalendar.TimeZone.GetUtcOffset(date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified));
        while (OffsetOn(day.AddDays(-7)) != OffsetOn(day.AddDays(30)))
            day = day.AddDays(1);
        return day;
    }

    // The factory of the clients throws its handlers away after a while: the provider outlives them.
    private sealed class Shared(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }
}
