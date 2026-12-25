using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Tests.Integration.Platform.Telemetry;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>The API, the service of the browser and the made-up site, all on this machine and all real but the site.</summary>
public sealed class PortalWorld : AgentEngineFactory, IAsyncLifetime
{
    public const string MailDomain = "codici.example.com";

    public const string SmsToken = "segreto-del-fornitore-di-prova";

    public const string SmsUrl = "https://api.example.com/api/webhooks/agent-codes/sms";

    public const string MailSecret = "whsec_MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTI=";

    private readonly ConcurrentQueue<Job> _jobs = new();

    private readonly string _key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private BrowserService? _browser;

    private FakePortal? _portal;

    public PortalWorld() => Page = new PortalModel(Model);

    public FakePortal Portal => _portal!;

    public BrowserService Browser => _browser!;

    /// <summary>Empty: the service of the browser is not configured.</summary>
    public bool HasBrowser { get; set; } = true;

    public bool HasMailbox { get; set; } = true;

    public List<PortalSmsNumber> Numbers { get; } = [];

    public ConcurrentDictionary<string, PortalMail> Mails { get; } = new();

    public PortalModel Page { get; }

    public ConcurrentBag<string> Logs { get; } = [];

    /// <summary>Where the API sends its traces, measures and logs: what is told of a site is read there too.</summary>
    internal OtlpCollector Collector { get; } = new();

    internal void Flush()
    {
        Services.GetRequiredService<TracerProvider>().ForceFlush();
        Services.GetRequiredService<MeterProvider>().ForceFlush();
        Services.GetRequiredService<LoggerProvider>().ForceFlush();
    }

    async Task IAsyncLifetime.InitializeAsync()
    {
        _portal = await FakePortal.StartAsync();
        _browser = await BrowserService.StartAsync(_portal);
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        Collector.Dispose();
        await _browser!.DisposeAsync();
        await _portal!.DisposeAsync();
    }

    public void Reset()
    {
        Portal.Reset();
        (HasBrowser, HasMailbox) = (true, true);
        Numbers.Clear();
        Mails.Clear();
        Page.Reset();
        _jobs.Clear();
    }

    /// <summary>Runs what the API left to the queue about the sites, until nothing is left.</summary>
    public async Task RunJobsAsync()
    {
        while (_jobs.TryDequeue(out var job))
        {
            await using var scope = Services.CreateAsyncScope();
            var arguments = job.Args.Select(argument => argument is CancellationToken ? CancellationToken.None : argument).ToArray();
            await (Task)job.Method.Invoke(ActivatorUtilities.GetServiceOrCreateInstance(scope.ServiceProvider, job.Type), arguments)!;
        }
    }

    /// <summary>What is written in clear in the queue.</summary>
    public string QueuedArguments() => JsonSerializer.Serialize(_jobs.SelectMany(job => job.Args.Where(argument => argument is not CancellationToken)));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", Collector.Address);
        builder.UseSetting("AgentObservability:HttpSampleRatio", "1");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentBrowser}"] = "true",
            [$"Features:{FeatureFlags.AgentSpidAccess}"] = "true",
            ["Email:ApiKey"] = "chiave-di-prova",
            ["Email:FromAddress"] = "prova@example.com",
            ["AgentPortals:SecretKey"] = _key,
            ["AgentPortals:Mailbox:Domain"] = MailDomain,
            ["AgentPortals:Mailbox:WebhookSecret"] = MailSecret,
            ["AgentPortals:Mailbox:ApiKey"] = "chiave-di-prova",
            ["AgentPortals:Sms:AuthToken"] = SmsToken,
            ["AgentPortals:Sms:WebhookUrl"] = SmsUrl,
            ["Logging:LogLevel:Casazen"] = "Debug",
        }));
        builder.ConfigureLogging(logging => logging.AddProvider(new LogCollector(Logs)));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IOptionsMonitor<PortalOptions>>(provider => new Settings(this, provider.GetRequiredService<IConfiguration>()));
            services.AddSingleton<IPortalCardSource, FakePortalCards>();
            services.AddSingleton<IPortalCardSource, FakeRegionCards>();
            services.RemoveAll<IPortalMailReader>();
            services.AddSingleton<IPortalMailReader>(new MailReader(Mails));
            services.RemoveAll<IAgentModel>();
            services.AddSingleton<IAgentModel>(Page);
            BackgroundJobClientMock
                .Setup(client => client.Create(It.Is<Job>(job => job.Type == typeof(PortalAccessJob)), It.IsAny<IState>()))
                .Callback<Job, IState>((job, _) => _jobs.Enqueue(job))
                .Returns("portal-job");
        });
    }

    // The settings a test changes while the API is at work.
    private sealed class Settings(PortalWorld world, IConfiguration configuration) : IOptionsMonitor<PortalOptions>
    {
        public PortalOptions CurrentValue
        {
            get
            {
                var options = configuration.GetSection(PortalOptions.SectionName).Get<PortalOptions>()!;
                options.Sms.Numbers = world.Numbers;
                options.Browser = world.HasBrowser ? new PortalBrowserOptions { Url = world.Browser.Url, Key = BrowserService.Key } : new PortalBrowserOptions();
                if (!world.HasMailbox)
                    options.Mailbox = new PortalMailboxOptions();
                return options;
            }
        }

        public PortalOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PortalOptions, string?> listener) => null;
    }

    private sealed class MailReader(ConcurrentDictionary<string, PortalMail> mails) : IPortalMailReader
    {
        public Task<PortalMail?> ReadAsync(string messageId, CancellationToken ct) => Task.FromResult(mails.GetValueOrDefault(messageId));
    }

    private sealed class LogCollector(ConcurrentBag<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}

/// <summary>Answers for the pages of the sites with what the test decides, and leaves the rest to the usual fake.</summary>
public sealed class PortalModel(FakeAgentModel inner) : IAgentModel
{
    private const string AboutPages = "A web page changed";

    /// <summary>From the elements shown to the reference to answer with. Without it no element is ever right.</summary>
    public Func<string, IReadOnlyList<PortalOutlineItem>, string> Choose { get; set; } = (_, _) => "none";

    public ConcurrentQueue<AgentModelRequest> Questions { get; } = new();

    public void Reset()
    {
        Choose = (_, _) => "none";
        Questions.Clear();
    }

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        if (!request.System.StartsWith(AboutPages, StringComparison.Ordinal))
            return inner.DecideAsync(request, ct);

        Questions.Enqueue(request);
        var question = JsonDocument.Parse(request.Messages[^1].Content).RootElement;
        var elements = question.GetProperty("page").GetProperty("elements").EnumerateArray()
            .Select(element => new PortalOutlineItem(
                element.GetProperty("ref").GetString()!, element.GetProperty("role").GetString()!, element.GetProperty("name").GetString()!,
                element.TryGetProperty("type", out var type) ? type.GetString() : null))
            .ToList();
        var answer = AgentJson.ToElement(new { @ref = Choose(question.GetProperty("wanted").GetString()!, elements) });
        return Task.FromResult(new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, answer, 50, 5, true));
    }
}
