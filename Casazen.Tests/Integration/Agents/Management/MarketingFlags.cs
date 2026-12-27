using Casazen.Core.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>
/// The marketing pages turned on while a test of the campaigns runs, and put back as they were at the end: the worlds are shared with tests written for an application that has
/// them off, as the versioned configuration does.
/// </summary>
internal sealed class MarketingFlags : IDisposable
{
    public static readonly IReadOnlyList<string> All =
    [
        FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingEmailTemplates, FeatureFlags.MarketingAudienceInsights,
        FeatureFlags.MarketingCampaignViewer, FeatureFlags.MarketingAllHomes,
    ];

    private readonly IConfiguration _configuration;
    private readonly Dictionary<string, string?> _before;

    private MarketingFlags(IConfiguration configuration)
    {
        _configuration = configuration;
        _before = All.ToDictionary(KeyOf, flag => configuration[KeyOf(flag)]);
        foreach (var flag in All)
            Turn(flag, on: true);
    }

    public static MarketingFlags On(IServiceProvider application) => new(application.GetRequiredService<IConfiguration>());

    public void Turn(string flag, bool on) => _configuration[KeyOf(flag)] = on ? "true" : "false";

    public void Dispose()
    {
        foreach (var (key, value) in _before)
            _configuration[key] = value;
    }

    private static string KeyOf(string flag) => $"Features:{flag}";
}
