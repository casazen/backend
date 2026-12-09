using Casazen.Core.Services;
using Casazen.Infrastructure.Services;

namespace Casazen.Web.Extensions;

/// <summary>
/// The options of the GDPR section, the marketing suppression list, the guest segmentation, the marketing studio and the campaigns.
/// Called by <see cref="ServiceCollectionExtensions.AddCasazenServices"/> in the position its registrations had when they were all in one method: the order of the
/// registrations matters for the services resolved as <c>IEnumerable&lt;T&gt;</c> and for the hosted services.
/// </summary>
public static class MarketingServiceCollectionExtensions
{
    public static IServiceCollection AddCasazenMarketingServices(this IServiceCollection services)
    {
        services.AddOptions<Casazen.Core.Options.GdprOptions>()
            .BindConfiguration(Casazen.Core.Options.GdprOptions.SectionName);
        services.AddScoped<ISuppressionService, SuppressionService>();
        services.AddScoped<IConditionEvaluator, ConditionEvaluator>();
        services.AddHttpClient<MarketingOpenEvents>(client =>
        {
            client.BaseAddress = new Uri("https://tourism.api.opendatahub.com/");
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        services.AddScoped<MarketingAiQuota>();
        services.AddScoped<MarketingStudio>();
        services.AddHttpClient(Casazen.Infrastructure.External.WikimediaCommonsClient.HttpClientName, client =>
        {
            client.Timeout = Casazen.Infrastructure.External.WikimediaCommonsClient.Timeout;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Casazen.Infrastructure.External.WikimediaCommonsClient.UserAgent);
        });
        services.AddScoped<Casazen.Infrastructure.External.WikimediaCommonsClient>();
        services.AddScoped<MarketingMediaLibrary>();
        services.AddScoped<ICampaignService, CampaignService>();
        services.AddScoped<CampaignViewerService>();
        services.AddOptions<Casazen.Core.Options.SocialPublishingOptions>()
            .BindConfiguration(Casazen.Core.Options.SocialPublishingOptions.SectionName);
        services.AddHttpClient<ISocialPublisher, Casazen.Infrastructure.External.AyrshareSocialPublisher>(
            Casazen.Infrastructure.External.AyrshareSocialPublisher.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
        services.AddScoped<MarketingSocialService>();
        services.AddScoped<Casazen.Infrastructure.Jobs.SocialPostPublishJob>();

        return services;
    }
}
