using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Casazen.BrowserHost;

/// <summary>One Chromium with a folder of its own, used once: the processes go away first, then everything they wrote.</summary>
internal sealed class ChromiumProcess : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(20);

    // The service ends a session by itself long before: this is for a service that no longer answers.
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);

    private readonly Process _keeper;

    private readonly string _folder;

    private ChromiumProcess(Process keeper, string folder)
    {
        _keeper = keeper;
        _folder = folder;
    }

    public string DownloadFolder => Path.Combine(_folder, "downloads");

    /// <summary>The keeper ends with its browser.</summary>
    public bool HasExited => _keeper.HasExited;

    public static async Task<(ChromiumProcess Process, Uri DevTools)> StartAsync(BrowserHostOptions options, string folder, int gatePort, CancellationToken ct)
    {
        var profile = Path.Combine(folder, "profile");
        ChromiumProcess? chromium = null;
        try
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(Path.Combine(profile, "Default"));
            Directory.CreateDirectory(Path.Combine(folder, "downloads"));
            // A PDF becomes a file to download instead of a viewer nobody can read from.
            await File.WriteAllTextAsync(
                Path.Combine(profile, "Default", "Preferences"),
                JsonSerializer.Serialize(new
                {
                    plugins = new { always_open_pdf_externally = true },
                    credentials_enable_service = false,
                    profile = new { password_manager_enabled = false },
                }),
                ct);

            var limit = TimeSpan.FromSeconds(options.MaxSessionSeconds) + Margin;
            var keeper = Start(BrowserKeeper.Command(folder, limit, options.Executable, Arguments(profile, gatePort, options.Sandbox)));
            chromium = new ChromiumProcess(keeper, folder);
            return (chromium, await DevToolsAsync(keeper, Path.Combine(profile, "DevToolsActivePort"), ct));
        }
        catch
        {
            if (chromium is null)
                await DeleteAsync(folder);
            else
                await chromium.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // The end of the pipe is the order to close everything.
        _keeper.StandardInput.Close();
        try
        {
            using var limit = new CancellationTokenSource(EndTimeout);
            await _keeper.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // Then it goes away below with the others.
        }

        _keeper.Dispose();
        // A keeper that was killed closed nothing. The folder waits for the processes: they would write it again.
        if (await ProcessTree.EndAsync(BrowserKeeper.CommandsOf(Path.GetDirectoryName(_folder)!, Path.GetFileName(_folder)), EndTimeout))
            await DeleteAsync(_folder);
    }

    public static async Task DeleteAsync(string folder)
    {
        // A child of the browser can still be closing its files.
        for (var attempt = 0; attempt < 10 && Directory.Exists(folder); attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100);
            }
        }
    }

    private static Process Start(ProcessStartInfo keeper)
    {
        try
        {
            return Process.Start(keeper)!;
        }
        catch (Win32Exception error)
        {
            throw new BrowserStartException(BrowserStartFailures.SayKeeper(error.NativeErrorCode));
        }
    }

    private static async Task<Uri> DevToolsAsync(Process keeper, string file, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < StartTimeout)
        {
            ct.ThrowIfCancellationRequested();
            if (keeper.HasExited)
                throw new BrowserStartException(BrowserStartFailures.Say(keeper.ExitCode));
            if (File.Exists(file) && await File.ReadAllLinesAsync(file, ct) is [var port, var path, ..])
                return new Uri($"ws://127.0.0.1:{port}{path}");
            await Task.Delay(50, ct);
        }

        throw new BrowserStartException($"Chromium is running but did not open its control port in {StartTimeout.TotalSeconds:0} seconds");
    }

    private static IEnumerable<string> Arguments(string profile, int gatePort, bool sandbox)
    {
        yield return "--headless=new";
        yield return $"--user-data-dir={profile}";
        yield return "--remote-debugging-port=0";
        yield return "--remote-debugging-address=127.0.0.1";
        // Everything leaves through the gate, the loopback included, and no name is resolved on this side.
        yield return $"--proxy-server=socks5://127.0.0.1:{gatePort}";
        yield return "--proxy-bypass-list=<-loopback>";
        yield return "--host-resolver-rules=MAP * ~NOTFOUND , EXCLUDE 127.0.0.1";
        yield return "--dns-over-https-mode=off";
        yield return "--disable-quic";
        yield return "--force-webrtc-ip-handling-policy=disable_non_proxied_udp";
        // One process for the whole page: its frames answer to the same session of the protocol. Each browser only ever sees the sites of one portal.
        yield return "--disable-site-isolation-trials";
        yield return "--disable-features=IsolateOrigins,site-per-process,HttpsUpgrades,HttpsFirstBalancedMode,Translate,OptimizationHints,MediaRouter,AutofillServerCommunication,CertificateTransparencyComponentUpdater,InterestFeedContentSuggestions";
        yield return "--disable-background-networking";
        yield return "--disable-component-update";
        yield return "--disable-default-apps";
        yield return "--disable-domain-reliability";
        yield return "--disable-extensions";
        yield return "--disable-sync";
        yield return "--disable-client-side-phishing-detection";
        yield return "--disable-breakpad";
        yield return "--disable-dev-shm-usage";
        yield return "--disable-gpu";
        yield return "--metrics-recording-only";
        yield return "--mute-audio";
        yield return "--no-default-browser-check";
        yield return "--no-first-run";
        yield return "--no-pings";
        yield return "--password-store=basic";
        yield return "--lang=it-IT";
        yield return "--accept-lang=it-IT,it";
        yield return "--window-size=1280,900";
        if (!sandbox)
            yield return "--no-sandbox";
        yield return "about:blank";
    }
}
