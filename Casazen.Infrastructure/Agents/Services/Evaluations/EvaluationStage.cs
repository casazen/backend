using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Platform;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Suggestions;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Http;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>Knows every service of the application, so that a round can have all of them again, on data of its own and with the ways out closed.</summary>
public sealed class AgentEvaluationBlueprint(IServiceCollection services)
{
    // What a business that bought everything can use, whatever this environment has turned on.
    private static readonly string[] On =
    [
        FeatureFlags.AgentEngine, FeatureFlags.AgentBuilder, FeatureFlags.AgentScripts, FeatureFlags.AgentWebhooks, FeatureFlags.GuestPortal, FeatureFlags.Routines,
        FeatureFlags.HostTaskAutomation, FeatureFlags.AgencyTier, FeatureFlags.OwnerMonthlyStatement, FeatureFlags.DashboardCleaningAssign, FeatureFlags.InterventionPayer,
        FeatureFlags.MarketplaceQuoteRequest, FeatureFlags.AgentMemory, FeatureFlags.OctorateConnector,
        // The judge reads here whether a case went wrong because of the provider.
        FeatureFlags.AgentObservability,
    ];

    // The round counts its own tokens, and nobody pays for these with the credit of an organization. No site is entered: behind it there is an authority.
    private static readonly string[] Off = [FeatureFlags.AiTokenCredit, FeatureFlags.AgentBrowser, FeatureFlags.AgentSpidAccess];

    // In a round of the training everything else is as this environment has it: the Builder is tried with what a person finds in the app.
    private static readonly string[] OffInTraining = [FeatureFlags.AgentBrowser, FeatureFlags.AgentSpidAccess];
    private static readonly string[] OnInTraining = [FeatureFlags.AgentObservability];

    // The round has no key to pay with and no browser to open a site with, whatever the configuration of the environment says.
    private static readonly string[] Emptied = ["Stripe:SecretKey", "Stripe:WebhookSecret", "AgentPortals:Browser:Url", "AgentPortals:Browser:Key", "AgentPortals:Mailbox:ApiKey"];

    public EvaluationStage Open(IServiceProvider application, string connectionString, AiOptions ai, long tokenLimit, Action overLimit, bool asInTheApp = false)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(ai);

        var ledger = new OutsideLedger();
        var clock = new EvaluationClock();
        var budget = new EvaluationBudget(application.GetRequiredService<IServiceScopeFactory>(), tokenLimit, overLimit);

        IServiceCollection copy = new ServiceCollection();
        foreach (var service in services)
            copy.Add(service);

        copy.RemoveAll<IHostedService>();
        Replace(copy, Configuration(application.GetRequiredService<IConfiguration>(), connectionString, asInTheApp));
        Replace(copy, application.GetRequiredService<ILoggerFactory>());
        // The names of the people are encrypted by the model of the database, which is built once for the whole process: with other keys it would have to be built again for every round.
        Replace(copy, application.GetRequiredService<IDataProtectionProvider>());
        Replace<TimeProvider>(copy, clock);
        Replace<IAiRuntimeSettings>(copy, new FixedAiSettings(ai));
        Replace<IAiBudgetGuard>(copy, budget);
        Replace(copy, new OutsideDelivery(false));
        ReplaceDatabase(copy, connectionString);
        CloseTheWaysOut(copy, ledger, new Uri(ai.ChatBaseUrl()));

        return new EvaluationStage(copy.BuildServiceProvider(), clock, ledger, budget, connectionString);
    }

    private static void CloseTheWaysOut(IServiceCollection copy, OutsideLedger ledger, Uri provider)
    {
        // The first filter is the outermost: it sees each client when everybody else has finished with it.
        copy.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter>(new OutsideHttpFilter(ledger, provider)));
        var jobs = new KeptJobs(ledger);
        Replace<IBackgroundJobClient>(copy, jobs);
        Replace<IRecurringJobManager>(copy, jobs);
        copy.RemoveAll<IBackgroundJobClientV2>();
        copy.RemoveAll<IRecurringJobManagerV2>();
        Replace<IEmailQueue>(copy, new KeptEmails(ledger));
        Replace<IPushNotificationService>(copy, new KeptPushes(ledger));
        Replace<IAgentWebhookSender>(copy, new KeptWebhooks(ledger));
        Replace<ISafeExternalHttpClient>(copy, new ClosedAddresses(ledger));
        Replace<IFileStorage>(copy, new FilesInMemory());
    }

    private static void ReplaceDatabase(IServiceCollection copy, string connectionString)
    {
        copy.RemoveAll<AppDbContext>();
        copy.RemoveAll<DbContextOptions<AppDbContext>>();
        copy.RemoveAll<DbContextOptions>();
        copy.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
        copy.AddDbContext<AppDbContext>((provider, options) =>
        {
            options.UseNpgsql(connectionString);
            if (provider.GetService<OperatorActionInterceptor>() is { } operatorActions)
                options.AddInterceptors(operatorActions);
        });
    }

    private static IConfiguration Configuration(IConfiguration application, string connectionString, bool asInTheApp)
    {
        var changes = (asInTheApp ? OnInTraining : On).Select(flag => KeyValuePair.Create($"Features:{flag}", (string?)"true"))
            .Concat((asInTheApp ? OffInTraining : Off).Select(flag => KeyValuePair.Create($"Features:{flag}", (string?)"false")))
            .Concat(Emptied.Select(key => KeyValuePair.Create(key, (string?)string.Empty)))
            .Append(KeyValuePair.Create("ConnectionStrings:DefaultConnection", (string?)connectionString));
        return new ConfigurationBuilder().AddConfiguration(application).AddInMemoryCollection(changes).Build();
    }

    private static void Replace<T>(IServiceCollection copy, T instance)
        where T : class
    {
        copy.RemoveAll<T>();
        copy.AddSingleton(instance);
    }
}

public sealed class EvaluationStage(ServiceProvider services, EvaluationClock clock, OutsideLedger ledger, EvaluationBudget budget, string connectionString) : IAsyncDisposable
{
    public IServiceProvider Services => services;

    public EvaluationClock Clock => clock;

    public OutsideLedger Ledger => ledger;

    public EvaluationBudget Budget => budget;

    /// <summary>The functions of the agents that are on here.</summary>
    public string[] AgentFlags()
    {
        var features = services.GetRequiredService<IFeatureFlags>();
        return [.. FeatureFlags.All.Where(flag => flag.StartsWith("Agent", StringComparison.Ordinal) && features.IsEnabled(flag)).Order(StringComparer.Ordinal)];
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        // The connections of a schema that is about to disappear, and the pooler has few of them for everybody.
        await using var connection = new NpgsqlConnection(connectionString);
        NpgsqlConnection.ClearPool(connection);
    }
}

/// <summary>The settings of the AI as they were when the round began: whoever changes them meanwhile changes the application and not the round.</summary>
internal sealed class FixedAiSettings(AiOptions options) : IAiRuntimeSettings
{
    public AiOptions Peek() => AiOptionsMerger.Clone(options);

    public Task<AiOptions> GetEffectiveAsync(CancellationToken cancellationToken = default) => Task.FromResult(Peek());

    public Task<AiAdminSettingsDto> GetAdminViewAsync(CancellationToken cancellationToken = default) => throw NotHere();

    public Task<AiAdminSettingsDto> UpdateAsync(UpdateAiSettingsCommand command, CancellationToken cancellationToken = default) => throw NotHere();

    private static InvalidOperationException NotHere() => new("The settings of the AI are neither shown nor changed during an evaluation.");
}
