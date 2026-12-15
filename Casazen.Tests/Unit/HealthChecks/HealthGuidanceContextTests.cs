using Casazen.Web.Extensions;
using Casazen.Web.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.HealthChecks;

public class HealthGuidanceContextTests
{
    private const string Setup = "Complete invoice setup in staff settings.";
    private const string PrivateText = "untrusted-payload-do-not-forward";

    [Fact]
    public void For_RegisteredChecks_OnlyFailuresGetGuidanceAndReportTextNeverPassesThrough()
    {
        using var services = new ServiceCollection().AddCasazenHealthChecks().BuildServiceProvider();
        var registrations = services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        Assert.NotEmpty(registrations);
        foreach (var registration in registrations)
        {
            var name = registration.Name;
            Assert.Null(HealthGuidanceContext.For(name, Entry(PrivateText, HealthStatus.Healthy)));
            var guidance = HealthGuidanceContext.For(name, Entry(PrivateText));
            Assert.NotNull(guidance);
            Assert.DoesNotContain(PrivateText, guidance);
            Assert.Equal(guidance, HealthGuidanceContext.For(name, Entry(null, HealthStatus.Unhealthy)));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("EMAIL")]
    [InlineData("database extra")]
    [InlineData("new-check")]
    public void For_UnknownName_IgnoresEvenRecognisedSignals(string name)
    {
        Assert.Null(HealthGuidanceContext.For(name, Entry(Setup)));
    }

    [Theory]
    [InlineData("database", "EF migration(s) not applied", "migration logs")]
    [InlineData("hangfire", "only by other instances", "worker heartbeat")]
    [InlineData("db-connections", "transaction pooler", "persistent sessions")]
    [InlineData("db-connections", "must be a whole number", "integer ranges")]
    [InlineData("email", "Marketing delivery events are refused", "webhook")]
    [InlineData("email", "Campaigns are sent from the transactional", "bounces")]
    [InlineData("storage", "local disk", "redeployment")]
    [InlineData("stripe", "Stripe__ConnectWebhookSecret", "Connect webhook")]
    [InlineData("einvoicing", "missing Billing__VatNumber", "VAT number")]
    [InlineData("einvoicing", "marked manual_required", "manual handling")]
    [InlineData("biometrics", "still loading", "operator")]
    [InlineData("auth0", "Management API client missing", "Role sync")]
    [InlineData("vercel", "Vercel__ProjectId", "project identifier")]
    [InlineData("api-url", "must use https", "iCal")]
    [InlineData("legal", "Subprocessor details still pending", "transfer mechanism")]
    [InlineData("social", "Social publishing (Meta)", "redirect URL")]
    [InlineData("comuni", "pilot comune(s)", "active ISTAT")]
    public void For_KnownSignal_UsesOnlyFixedDeploymentAdvice(string name, string signal, string expected)
    {
        var guidance = HealthGuidanceContext.For(name, Entry($"{PrivateText} {signal} {PrivateText}"));

        Assert.NotNull(guidance);
        Assert.Contains("backend deployment", guidance);
        Assert.Contains(expected, guidance);
        Assert.DoesNotContain(PrivateText, guidance);
        Assert.Equal(HealthGuidanceContext.For(name, Entry(signal)), guidance);
    }

    [Fact]
    public void For_MultipleProblems_CombinesOnlySignalsOfThatCheck()
    {
        var guidance = HealthGuidanceContext.For("email", Entry(
            $"Email__FromAddress {PrivateText} App__PublicSiteBaseUrl {PrivateText} Stripe__ConnectWebhookSecret"));

        Assert.NotNull(guidance);
        Assert.Contains("sender address", guidance);
        Assert.Contains("Email links", guidance);
        Assert.DoesNotContain("Connect webhook", guidance);
        Assert.DoesNotContain(PrivateText, guidance);
    }

    [Fact]
    public void For_IncompletePlatformSetup_UsesOnlyTheStaffPathAndKnownBooleanSignals()
    {
        var entry = Entry(Setup, data: new Dictionary<string, object>
        {
            ["issuerReady"] = false,
            ["channelReady"] = false,
            ["sendingEnabled"] = false,
            ["preservationReady"] = false,
            ["sandbox"] = false,
            ["unexpected"] = PrivateText,
        });

        var guidance = HealthGuidanceContext.For("einvoicing", entry);

        Assert.NotNull(guidance);
        Assert.Contains("/app/admin/settings/invoicing", guidance);
        Assert.Contains("Issuer setup is incomplete", guidance);
        Assert.Contains("connection test", guidance);
        Assert.Contains("Sending is switched off", guidance);
        Assert.Contains("external legal preservation", guidance);
        Assert.Contains("Never enable sending", guidance);
        Assert.DoesNotContain("backend deployment", guidance);
        Assert.DoesNotContain(PrivateText, guidance);
    }

    [Fact]
    public void For_Sandbox_IgnoresNonBooleanDataAndLiveOnlyRequirements()
    {
        var entry = Entry(Setup, data: new Dictionary<string, object>
        {
            ["issuerReady"] = "false",
            ["channelReady"] = PrivateText,
            ["sendingEnabled"] = false,
            ["preservationReady"] = false,
            ["sandbox"] = true,
        });

        var guidance = HealthGuidanceContext.For("einvoicing", entry);

        Assert.NotNull(guidance);
        Assert.Contains("Sandbox accepts test data only", guidance);
        Assert.Contains("Sending is switched off", guidance);
        Assert.DoesNotContain("preservation", guidance);
        Assert.DoesNotContain("Issuer setup is incomplete", guidance);
        Assert.DoesNotContain("channel is unverified", guidance);
        Assert.DoesNotContain(PrivateText, guidance);
    }

    private static HealthReportEntry Entry(string? description, HealthStatus status = HealthStatus.Degraded,
        IReadOnlyDictionary<string, object>? data = null) =>
        new(status, description, TimeSpan.Zero, new InvalidOperationException(PrivateText),
            data ?? new Dictionary<string, object> { ["payload"] = PrivateText }, [PrivateText]);
}
