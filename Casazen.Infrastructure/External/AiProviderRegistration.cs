using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.External;

public static class AiProviderRegistration
{
    /// <summary>
    /// The AI provider (section <c>Ai</c>, plus the admin override). Registered once, from Program.cs.
    /// <see cref="SwitchingAiProvider"/> reads the settings of each call: an active external provider goes through the
    /// platform budget (<see cref="BudgetGuardedAiProvider"/>); otherwise nothing is sent outside.
    /// </summary>
    public static IServiceCollection AddCasazenAiProvider(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(AiOptions.SectionName);
        services.Configure<AiOptions>(section);
        services.Configure<AiCacheOptions>(section.GetSection("Cache"));
        services.AddSingleton<IAiResponseCache, AiResponseCache>();
        services.AddScoped<PlatformAiBudgetGuard>();
        services.AddScoped<IOrgAiCredit, OrgAiCreditService>();
        services.AddScoped<IAiBudgetGuard, OrgAiCreditBudgetGuard>();
        services.AddSingleton<IAiRuntimeSettings, AiRuntimeSettings>();
        services.AddScoped<DeepSeekAiProvider>();
        services.AddScoped<StubAiProvider>();
        services.AddScoped<IAiProvider, SwitchingAiProvider>();
        // The check-in reads the identity document in the process (LocalCheckInDocumentReader, registered with the self-hosted identity verification), never as an
        // ICheckInDocumentReader by an AI provider. The one exception is the opt-in review of the fields the local reading missed: the guest consents before the photo
        // is sent and Features:CheckInAiDocumentReview is on; it is a separate service, outside the identity path (ADR-013-R21 and decision D5 are to be amended).
        services.AddScoped<IDocumentAiReviewer, AiDocumentReviewer>();

        services.AddHttpClient("DeepSeek", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient(DeepSeekAiProvider.LongCallHttpClientName, client => client.Timeout = TimeSpan.FromSeconds(90));
        services.AddScoped<IWebSearchClient, DeepSeekWebSearchClient>();
        services.AddHttpClient(WikipediaPlaceResearch.HttpClientName, client =>
        {
            client.Timeout = WikipediaPlaceResearch.Timeout;
            client.MaxResponseContentBufferSize = 4_000_000;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(WikipediaPlaceResearch.UserAgent);
        });
        services.AddScoped<IPublicPlaceResearch, WikipediaPlaceResearch>();
        services.AddScoped<IAiSupplierDiscoveryService, AiSupplierDiscoveryService>();

        return services;
    }
}
