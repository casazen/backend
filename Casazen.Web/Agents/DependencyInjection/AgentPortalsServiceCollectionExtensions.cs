using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Web.Agents.Mapping;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>The sites the clients connected: the isolated browser, what they entrusted, the codes and the two tools of the flows.</summary>
public static class AgentPortalsServiceCollectionExtensions
{
    // The longest action waits a minute for the page; the margin is for its picture or its file.
    private static readonly TimeSpan BrowserTimeout = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan MailTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddAgentPortals(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<PortalOptions>().BindConfiguration(PortalOptions.SectionName)
            // Whatever the settings say: with real clients a card nobody tried stays closed.
            .PostConfigure<IHostEnvironment>((options, environment) => options.AllowUnverified &= !environment.IsProduction());

        services.AddSingleton<IPortalCardSource, EmbeddedPortalCards>();
        services.AddSingleton<IPortalCatalog, PortalCatalog>();
        services.AddSingleton<PortalVault>();
        services.AddSingleton<PortalCodeChannels>();
        services.AddSingleton<PortalStore>();
        services.AddSingleton<IPortalSmsProvider, TwilioPortalSmsProvider>();

        // Straight to the service, and without the logs of the calls: their addresses name the open sessions.
        services.AddHttpClient<IPortalBrowser, PortalBrowserClient>(client => client.Timeout = BrowserTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddHttpClient<IPortalMailReader, ResendPortalMailReader>(client => client.Timeout = MailTimeout);

        services.AddScoped<PortalReceipts>();
        services.AddScoped<PortalPageRepair>();
        services.AddScoped<PortalProcedure>();
        services.AddScoped<PortalWaits>();
        services.AddScoped<PortalAccessWait>();
        services.AddScoped<PortalFollowUp>();
        services.AddScoped<PortalSignIn>();
        services.AddScoped<PortalCodes>();
        services.AddScoped<PortalSmsInbox>();
        services.AddScoped<PortalChecker>();
        services.AddScoped<PortalCredentialLetter>();
        services.AddScoped<PortalWorker>();
        services.AddScoped<IPortalWork>(provider => provider.GetRequiredService<PortalWorker>());
        services.AddScoped<IPortalConnectionService, PortalConnectionService>();
        services.AddScoped<IPortalAssistedAccess, PortalAssistedAccess>();
        services.AddScoped<IPortalHolderExit, PortalHolderExit>();
        services.AddScoped<PortalAccessJob>();
        services.AddScoped<PortalReminderJob>();

        services.AddAgentTool<PortalReadTool>();
        services.AddAgentTool<PortalSubmitTool>();
        services.AddAgentStepExecutor<BrowserStepExecutor>();
        services.AddScoped<IAgentStepTargets, PortalStepTargets>();
        services.AddAgentTexts(PortalTexts.Resources);
        services.AddScoped<AgentPortalDtoMapper>();
        return services;
    }
}
