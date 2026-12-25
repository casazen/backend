extern alias BrowserHost;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Casazen.Core.Agents.Models;
using Xunit;
using Keeper = BrowserHost::Casazen.BrowserHost.BrowserKeeper;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>However the work on a site ends, no process and no file of its browser stays on the machine.</summary>
[SupportedOSPlatform("linux")]
public sealed class BrowserLeftoversTests : IAsyncLifetime
{
    private const int KillSignal = 9;

    // It goes to a session of its own, loses its parent and refuses to end: what the worst child of a browser could do.
    private const string Runaway = "(setsid sh -c 'trap \"\" TERM HUP INT; while :; do sleep 1; done' >/dev/null 2>&1 &)";

    private readonly List<string> _made = [];

    private FakePortal _portal = null!;

    public async Task InitializeAsync() => _portal = await FakePortal.StartAsync();

    public async Task DisposeAsync()
    {
        await _portal.DisposeAsync();
        foreach (var file in _made)
            File.Delete(file);
    }

    [Fact]
    public async Task SessionThatIsClosed_LeavesNothing()
    {
        await using var service = await BrowserService.StartAsync(_portal);
        using var client = service.Client();
        var session = await service.OpenAsync(client);
        Assert.True(BrowserService.ProcessesIn(service.Folder).Count > 2);

        await client.DeleteAsync($"{PortalBrowserProtocol.SessionsPath}/{session}");

        Assert.Empty(BrowserService.ProcessesIn(service.Folder));
        Assert.Empty(Directory.GetDirectories(service.Folder));
    }

    [Fact]
    public async Task BrowserThatEndsAtOnce_LeavesNothing()
    {
        await using var service = await BrowserService.StartAsync(_portal, ("Browser:Executable", Program($"{Runaway}\nexit 3")));
        using var client = service.Client();

        var response = await client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(service.Logs, line => line.Contains("code 3", StringComparison.Ordinal));
        Assert.Empty(BrowserService.ProcessesIn(service.Folder));
        Assert.Empty(Directory.GetDirectories(service.Folder));
    }

    [Fact]
    public async Task BrowserThatDoesNotExist_LeavesNothing()
    {
        await using var service = await BrowserService.StartAsync(_portal, ("Browser:Executable", "/nowhere/chromium"));
        using var client = service.Client();

        var response = await client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(service.Logs, line => line.Contains("there is no program at Browser:Executable", StringComparison.Ordinal));
        Assert.Empty(BrowserService.ProcessesIn(service.Folder));
        Assert.Empty(Directory.GetDirectories(service.Folder));
    }

    [Fact]
    public async Task BuildThatLostThePermissionToRun_StillOpensTheBrowser()
    {
        // As the artifacts of the CI give it back: every file can only be read.
        var file = Path.Combine(AppContext.BaseDirectory, "Casazen.BrowserHost");
        var mode = File.GetUnixFileMode(file);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            await using var service = await BrowserService.StartAsync(_portal);
            using var client = service.Client();

            await service.OpenAsync(client);
        }
        finally
        {
            File.SetUnixFileMode(file, mode);
        }
    }

    [Fact]
    public async Task BrowserThatCannotRun_SaysWhy()
    {
        var file = Program("exit 0");
        File.SetUnixFileMode(file, UnixFileMode.UserRead);
        await using var service = await BrowserService.StartAsync(_portal, ("Browser:Executable", file));
        using var client = service.Client();

        await client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session());

        Assert.Contains(service.Logs, line => line.Contains("does not allow the program at Browser:Executable to run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BrowserWithoutItsSandbox_SaysWhyInWordsOfTheServiceOnly()
    {
        // What Chromium writes with an address next to it, and a child that keeps its output open.
        await using var service = await BrowserService.StartAsync(
            _portal,
            ("Browser:Executable", Program($"echo 'https://portale.test/?chiave=segreta' >&2\necho '[1:1:FATAL:zygote_host_impl_linux.cc:145] No usable sandbox! If you are running' >&2\n(sleep 600 &)\nexit 134")));
        using var client = service.Client();

        var response = await client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(service.Logs, line => line.Contains("does not let Chromium make its sandbox", StringComparison.Ordinal));
        Assert.DoesNotContain(service.Logs, line => line.Contains("segreta", StringComparison.Ordinal) || line.Contains("zygote", StringComparison.Ordinal));
        Assert.Empty(BrowserService.ProcessesIn(service.Folder));
        Assert.Empty(Directory.GetDirectories(service.Folder));
    }

    [Fact]
    public async Task Sandbox_ProtectsThePagesOrTheServiceSaysWhyItCannot()
    {
        await using var service = await BrowserService.StartAsync(_portal, ("Browser:Sandbox", "true"));
        using var client = service.Client();
        if (Environment.IsPrivilegedProcess)
        {
            var response = await client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session());

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains(service.Logs, line => line.Contains("Chromium gives no sandbox to root", StringComparison.Ordinal));
            return;
        }

        await service.OpenAsync(client);

        // A page that has just been born puts its filter of the system calls (2) on a moment later.
        await UntilAsync(() =>
        {
            var pages = BrowserService.ProcessesIn(service.Folder).Where(process => process.Contains("--type=renderer", StringComparison.Ordinal)).ToList();
            return pages.Count > 0 && pages.All(page => BrowserService.TextOf($"/proc/{page.Split(' ')[0]}/status").Contains("Seccomp:\t2", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task RequestGivenUp_LeavesNothing()
    {
        // It never opens the port the service waits for.
        await using var service = await BrowserService.StartAsync(_portal, ("Browser:Executable", Program($"{Runaway}\nwhile :; do sleep 1; done")));
        using var client = service.Client();
        using var patience = new CancellationTokenSource();
        var opening = client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session(), patience.Token);
        await UntilAsync(() => BrowserService.ProcessesIn(service.Folder).Count >= 4);

        await patience.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        await BrowserService.AssertNothingLeftAsync(service.Folder, seconds: 20);
    }

    [Fact]
    public async Task ServiceThatIsKilled_LeavesNothing()
    {
        var folder = BrowserService.NewFolder();
        using var service = await StartApartAsync(folder);
        Assert.True(BrowserService.ProcessesIn(folder).Count > 2);

        Assert.Equal(0, kill(service.Id, KillSignal));

        await service.WaitForExitAsync();
        await BrowserService.AssertNothingLeftAsync(folder, seconds: 20);
        Directory.Delete(folder);
        File.Delete($"{folder}.lock");
    }

    [Fact]
    public async Task KeeperThatIsKilled_LeavesNothing()
    {
        await using var service = await BrowserService.StartAsync(_portal);
        using var client = service.Client();
        await service.OpenAsync(client);
        var keeper = Assert.Single(BrowserService.ProcessesIn(service.Folder), process => process.Contains("--keep-browser", StringComparison.Ordinal));

        Assert.Equal(0, kill(int.Parse(keeper.Split(' ')[0]), KillSignal));

        // The service looks at its sessions every three seconds.
        await BrowserService.AssertNothingLeftAsync(service.Folder, seconds: 30);
    }

    [Fact]
    public async Task ServiceThatStarts_ClosesWhatThePreviousOneLeft()
    {
        var folder = BrowserService.NewFolder();
        var profile = Path.Combine(folder, "0a1b2c3d", "profile");
        Directory.CreateDirectory(profile);
        using var left = Process.Start(Program($"{Runaway.Replace("&)", $"--user-data-dir={profile} &)", StringComparison.Ordinal)}\nwhile :; do sleep 1; done"), $"--user-data-dir={profile}");
        await UntilAsync(() => BrowserService.ProcessesIn(folder).Count >= 2);

        await using var service = await BrowserService.StartAsync(_portal, ("Browser:WorkFolder", folder));

        Assert.Empty(BrowserService.ProcessesIn(folder));
        Assert.Empty(Directory.GetDirectories(folder));
    }

    [Fact]
    public async Task SecondServiceInTheSameFolder_DoesNotStartAndDoesNotTouchTheFirst()
    {
        await using var service = await BrowserService.StartAsync(_portal);
        using var client = service.Client();
        var session = await service.OpenAsync(client);

        await Assert.ThrowsAnyAsync<IOException>(() => BrowserService.StartAsync(_portal, ("Browser:WorkFolder", service.Folder)));

        Assert.True((await BrowserService.ActAsync(client, session, new PortalBrowserAction(PortalBrowserActions.Outline))).Ok);
    }

    /// <summary>The service as it runs in production, a process of its own, with a browser at work.</summary>
    private static async Task<Process> StartApartAsync(string folder)
    {
        var start = Keeper.Program();
        start.RedirectStandardOutput = true;
        foreach (var (name, value) in BrowserService.Settings(folder))
            start.Environment[name.Replace(":", "__", StringComparison.Ordinal)] = value;
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        // It starts next to the settings of the API, that would keep it from saying where it listens.
        start.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var service = Process.Start(start)!;
        const string Address = "Now listening on: ";
        using var patience = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (await service.StandardOutput.ReadLineAsync(patience.Token) is { } line)
        {
            if (line.IndexOf(Address, StringComparison.Ordinal) is var at and >= 0)
            {
                using var client = BrowserService.ClientOf(line[(at + Address.Length)..].Trim());
                (await client.PostAsJsonAsync(PortalBrowserProtocol.SessionsPath, BrowserService.Session())).EnsureSuccessStatusCode();
                return service;
            }
        }

        throw new InvalidOperationException("The service did not start.");
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
            await Task.Delay(50);
        }
    }

    private string Program(string text)
    {
        var file = Path.Combine(Path.GetTempPath(), $"cz-program-{Guid.NewGuid():N}");
        _made.Add(file);
        File.WriteAllText(file, $"#!/bin/sh\n{text}\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int process, int signal);
}
