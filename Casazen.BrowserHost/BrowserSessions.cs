using System.Collections.Concurrent;
using System.Security.Cryptography;
using Casazen.Core.Agents.Models;
using Microsoft.Extensions.Options;

namespace Casazen.BrowserHost;

/// <summary>The browsers at work. Every session ends: at the request of the API, when its time is over, or with this service.</summary>
internal sealed partial class BrowserSessions(IOptions<BrowserHostOptions> options, ILogger<BrowserSessions> logger) : BackgroundService, IAsyncDisposable
{
    private const int SessionFolderLength = 8;

    private static readonly TimeSpan Round = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan CleanTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, BrowserSession> _open = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _places = new(options.Value.MaxSessions, options.Value.MaxSessions);

    private readonly CancellationTokenSource _ending = new();

    private FileStream? _claim;

    public int Count => _open.Count;

    /// <summary>Null when every place is taken.</summary>
    public async Task<string?> OpenAsync(PortalBrowserSession request, CancellationToken ct)
    {
        if (!await _places.WaitAsync(TimeSpan.Zero, ct))
            return null;

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _ending.Token);
            _open[id] = await BrowserSession.OpenAsync(request, options.Value, Path.Combine(options.Value.WorkFolder, id[..SessionFolderLength]), both.Token);
        }
        catch
        {
            _places.Release();
            throw;
        }

        // Whoever closes them all may have looked before this one was there.
        if (_ending.IsCancellationRequested)
        {
            await CloseAsync(id);
            return null;
        }

        LogOpened(_open.Count);
        return id;
    }

    public BrowserSession? Find(string id) => _open.TryGetValue(id, out var session) && !session.IsOver ? session : null;

    public async Task CloseAsync(string id)
    {
        if (!_open.TryRemove(id, out var session))
            return;

        try
        {
            await session.DisposeAsync();
        }
        finally
        {
            _places.Release();
            LogClosed(_open.Count);
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        var folder = options.Value.WorkFolder;
        // Two services in the same folder would close each other's browsers. The system lets go of it also when this one is killed.
        _claim ??= new FileStream($"{folder}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        // What an interrupted service left behind: browsers at work, with the cookies and the files of a client.
        if (!await ProcessTree.EndAsync(BrowserKeeper.CommandsOf(folder), CleanTimeout))
            throw new InvalidOperationException("The browsers of the previous run are still there");
        await ChromiumProcess.DeleteAsync(folder);
        Directory.CreateDirectory(folder);
        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await CloseAllAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAllAsync();
        if (_claim is not null)
        {
            if (await ProcessTree.EndAsync(BrowserKeeper.CommandsOf(options.Value.WorkFolder), CleanTimeout))
                await ChromiumProcess.DeleteAsync(options.Value.WorkFolder);
            await _claim.DisposeAsync();
            _claim = null;
        }

        Dispose();
    }

    private async Task CloseAllAsync()
    {
        await _ending.CancelAsync();
        await Task.WhenAll(_open.Keys.Select(CloseAsync));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Round);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                foreach (var (id, _) in _open.Where(session => session.Value.IsOver).ToList())
                    await CloseAsync(id);
            }
        }
        catch (OperationCanceledException)
        {
            // The service is stopping and closes them all.
        }
    }

    [LoggerMessage(LogLevel.Information, "Browser opened, {Count} at work")]
    private partial void LogOpened(int count);

    [LoggerMessage(LogLevel.Information, "Browser closed, {Count} at work")]
    private partial void LogClosed(int count);
}
