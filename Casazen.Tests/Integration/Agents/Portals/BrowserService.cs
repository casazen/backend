extern alias BrowserHost;

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;
using App = BrowserHost::Casazen.BrowserHost.BrowserHostApp;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>The real service of the isolated browser with a real Chromium, on this machine. The two made-up names are the only ones it finds here.</summary>
public sealed class BrowserService : IAsyncDisposable
{
    public const string Key = "chiave-di-prova-del-browser-0123456789";

    // Where the machines that run the tests keep it. A machine without it cannot say that the browser works: the test fails and says why.
    private static readonly string[] Places =
        ["/opt/pw-browsers/chromium", "/usr/bin/google-chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser"];

    private readonly WebApplication _app;

    private readonly string _folder;

    private readonly Collector _collector;

    private BrowserService(WebApplication app, string folder, Collector collector) => (_app, _folder, _collector) = (app, folder, collector);

    public string Url => _app.Urls.Single();

    public string Folder => _folder;

    /// <summary>All that the service wrote in its logs.</summary>
    public List<string> Logs => _collector.Lines;

    /// <summary>What went wrong inside it, such as a browser that does not start.</summary>
    public List<string> Errors => _collector.Errors;

    public static async Task<BrowserService> StartAsync(FakePortal portal, params (string Key, string Value)[] settings)
    {
        var folder = NewFolder();
        var collector = new Collector();
        var app = App.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(collector);
            var values = Settings(folder);
            values[$"Browser:LocalHosts:{FakePortal.Host}"] = $"127.0.0.1:{portal.Port}";
            values[$"Browser:LocalHosts:{FakePortal.ProviderHost}"] = $"127.0.0.1:{portal.Port}";
            foreach (var (key, value) in settings)
                values[key] = value;
            builder.Configuration.AddInMemoryCollection(values);
        });
        await app.StartAsync();
        return new BrowserService(app, folder, collector);
    }

    // Short: Chromium opens a socket below it, and the system allows about a hundred characters.
    public static string NewFolder() => Path.Combine("/tmp", $"cz-{Guid.NewGuid():N}"[..11]);

    public static Dictionary<string, string?> Settings(string folder) => new()
    {
        ["Browser:Key"] = Key,
        ["Browser:Executable"] = Chromium(),
        // The machines of the tests run as root, where Chromium refuses its own sandbox.
        ["Browser:Sandbox"] = "false",
        ["Browser:WorkFolder"] = folder,
    };

    public HttpClient Client(string? key = Key) => ClientOf(Url, key);

    public static HttpClient ClientOf(string url, string? key = Key)
    {
        var client = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromMinutes(2) };
        if (key is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    /// <summary>What is still running for a service that works in <paramref name="folder"/>: browsers, their children, whoever inherited their environment.</summary>
    public static IReadOnlyList<string> ProcessesIn(string folder) =>
    [
        .. from process in Directory.GetDirectories("/proc")
           where int.TryParse(Path.GetFileName(process), out _)
           let command = TextOf(Path.Combine(process, "cmdline"))
           where command.Contains($"{folder}/", StringComparison.Ordinal) || TextOf(Path.Combine(process, "environ")).Contains($"TMPDIR={folder}/", StringComparison.Ordinal)
           select $"{Path.GetFileName(process)} {command.Replace('\0', ' ')}",
    ];

    /// <summary>Fails when something of the service is still running, or its files are still there, after a while.</summary>
    public static async Task AssertNothingLeftAsync(string folder, int seconds = 45)
    {
        var watch = Stopwatch.StartNew();
        while (ProcessesIn(folder).Count > 0 || SessionsIn(folder) > 0)
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds))
                Assert.Fail($"{SessionsIn(folder)} folders and these processes are still there:\n{string.Join('\n', ProcessesIn(folder))}");
            // The folder goes away last, when only the one that deletes it is left.
            if (SessionsIn(folder) == 0)
                Assert.DoesNotContain(ProcessesIn(folder), process => !process.Contains("--keep-browser", StringComparison.Ordinal));
            await Task.Delay(100);
        }
    }

    public async Task<string> OpenAsync(HttpClient client, PortalBrowserSession? session = null)
    {
        var response = await client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, session ?? Session(), JsonSerializerOptions.Web);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {string.Join('\n', Errors)}");
        return (await response.Content.ReadFromJsonAsync<PortalBrowserSessionId>())!.Id;
    }

    public static PortalBrowserSession Session(string[]? secretHosts = null, int seconds = 120, int idle = 60, string? state = null, string[]? hosts = null) =>
        new(hosts ?? [FakePortal.Host], [], secretHosts ?? [FakePortal.Host], seconds, idle, State: state);

    public static async Task<PortalBrowserReply> ActAsync(HttpClient client, string session, PortalBrowserAction action)
    {
        var response = await client.PostAsJsonAsync($"{PortalBrowserProtocol.SessionsPath}/{session}/actions", action, JsonSerializerOptions.Web);
        return (await response.Content.ReadFromJsonAsync<PortalBrowserReply>())!;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await AssertNothingLeftAsync(_folder);
        Assert.False(Directory.Exists(_folder));
    }

    private static int SessionsIn(string folder) => Directory.Exists(folder) ? Directory.GetDirectories(folder).Length : 0;

    /// <summary>Empty when the file is gone, as those of a process that ends while it is looked at.</summary>
    public static string TextOf(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static string Chromium() =>
        new[] { Environment.GetEnvironmentVariable("TEST_CHROMIUM") }.Concat(Places).FirstOrDefault(File.Exists)
        ?? throw new InvalidOperationException("These tests need Chromium: install it or write its path in TEST_CHROMIUM.");

    private sealed class Collector : ILoggerProvider, ILogger
    {
        private readonly Lock _writing = new();

        public List<string> Lines { get; } = [];

        public List<string> Errors { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = $"{formatter(state, exception)} {exception}";
            lock (_writing)
            {
                Lines.Add(line);
                if (logLevel >= LogLevel.Error)
                    Errors.Add(line);
            }
        }

        public void Dispose()
        {
        }
    }
}
