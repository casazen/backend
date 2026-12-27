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
        services.AddScoped<Casazen.Infrastructure.Marketing.Services.MarketingAudienceReader>();
        services.AddOptions<Casazen.Core.Options.SocialPublishingOptions>()
            .BindConfiguration(Casazen.Core.Options.SocialPublishingOptions.SectionName);
        // No validation at startup: a missing or invalid Social value turns publishing off and the health check «social» degraded.
        services.AddOptions<Casazen.Core.Options.SocialOptions>().BindConfiguration(Casazen.Core.Options.SocialOptions.SectionName);
        services.AddOptions<Casazen.Core.Options.MetaSocialOptions>().BindConfiguration(Casazen.Core.Options.MetaSocialOptions.SectionName);
        services.AddHttpClient<Casazen.Infrastructure.External.AyrshareSocialPublisher>(
            Casazen.Infrastructure.External.AyrshareSocialPublisher.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
        services.AddTransient<ISocialPublisher>(sp => sp.GetRequiredService<Casazen.Infrastructure.External.AyrshareSocialPublisher>());
        // The URLs carry the appsecret_proof, the OAuth exchanges the code and the client secret: no redirect is followed and the HTTP client
        // logs, which print URLs, are removed.
        services.AddHttpClient<Casazen.Infrastructure.External.Meta.MetaGraphClient>(Casazen.Infrastructure.External.Meta.MetaGraphClient.HttpClientName,
                client =>
                {
                    client.BaseAddress = Casazen.Infrastructure.External.Meta.MetaGraphClient.BaseAddress;
                    client.Timeout = TimeSpan.FromSeconds(60);
                })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
        services.AddTransient<ISocialPublisher, Casazen.Infrastructure.External.Meta.MetaSocialPublisher>();
        services.AddScoped<SocialPublishers>();
        services.AddScoped<Casazen.Infrastructure.External.Meta.MetaSocialConnector>();
        services.AddScoped<SocialMediaPreparer>();
        services.AddScoped<MarketingSocialService>();
        services.AddScoped<Casazen.Infrastructure.Jobs.SocialPostPublishJob>();
        services.AddScoped<Casazen.Infrastructure.Jobs.SocialConnectionCheckJob>();
        services.AddScoped<Casazen.Infrastructure.Jobs.MetaUserDataDeletionJob>();

        return services;
    }
}
