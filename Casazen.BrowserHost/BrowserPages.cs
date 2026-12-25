using System.Collections.Concurrent;
using System.Text.Json;

namespace Casazen.BrowserHost;

/// <summary>The windows of one browser. The current one is the last a site opened that is still there.</summary>
internal sealed class BrowserPages : IAsyncDisposable
{
    private readonly DevToolsConnection _connection = new();

    private readonly int _width;

    private readonly int _height;

    private readonly Lock _gate = new();

    private readonly List<BrowserPage> _open = [];

    private readonly ConcurrentDictionary<string, byte> _known = new(StringComparer.Ordinal);

    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly CancellationTokenSource _closing = new();

    private volatile bool _acceptDialog;

    private volatile BrowserDownload? _download;

    private BrowserPages(int width, int height)
    {
        _width = width;
        _height = height;
        _connection.Received += OnReceived;
    }

    public string? LastDialog { get; private set; }

    public BrowserPage Current
    {
        get
        {
            lock (_gate)
                return _open.Count > 0 ? _open[^1] : throw new DevToolsException("no page is open");
        }
    }

    public static async Task<BrowserPages> ConnectAsync(Uri devTools, int width, int height, CancellationToken ct)
    {
        var pages = new BrowserPages(Math.Clamp(width, 320, 1920), Math.Clamp(height, 320, 1600));
        try
        {
            await pages._connection.ConnectAsync(devTools, ct);
            await pages.SendAsync("Browser.setDownloadBehavior", new { behavior = "deny", eventsEnabled = true }, ct);
            await pages.SendAsync("Target.setDiscoverTargets", new { discover = true }, ct);
            await pages._first.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            return pages;
        }
        catch
        {
            await pages.DisposeAsync();
            throw;
        }
    }

    public Task<JsonElement> SendAsync(string method, object? parameters, CancellationToken ct) => _connection.SendAsync(method, parameters, null, ct);

    /// <summary>Whether the box the next action opens gets a yes. What the last box said is forgotten here.</summary>
    public void PrepareDialog(bool accept)
    {
        _acceptDialog = accept;
        LastDialog = null;
    }

    public async Task<BrowserDownload> AllowOneDownloadAsync(string folder, int maxBytes, CancellationToken ct)
    {
        var download = new BrowserDownload(folder, maxBytes, async () =>
        {
            _download = null;
            await SendAsync("Browser.setDownloadBehavior", new { behavior = "deny", eventsEnabled = true }, _closing.Token);
        });
        _download = download;
        await SendAsync("Browser.setDownloadBehavior", new { behavior = "allowAndName", downloadPath = folder, eventsEnabled = true }, ct);
        return download;
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        await _connection.DisposeAsync();
    }

    private void OnReceived(string? session, string method, JsonElement data)
    {
        switch (method)
        {
            case "Target.targetCreated":
                var target = data.GetProperty("targetInfo");
                if (target.GetProperty("type").GetString() == "page" && _known.TryAdd(target.GetProperty("targetId").GetString()!, 0))
                    _ = AttachAsync(target.GetProperty("targetId").GetString()!);
                break;
            case "Target.targetDestroyed":
                lock (_gate)
                    _open.RemoveAll(page => page.Id == data.GetProperty("targetId").GetString());
                break;
            case "Page.javascriptDialogOpening":
                LastDialog = data.GetProperty("message").GetString();
                // A notice has only «OK»; leaving a page is what the action asked for.
                var accept = _acceptDialog || data.GetProperty("type").GetString() is "alert" or "beforeunload";
                _ = AnswerDialogAsync(session, accept);
                break;
            case "Network.responseReceived" when data.GetProperty("type").GetString() == "Document":
                Find(session)?.Answered(data.GetProperty("frameId").GetString()!, data.GetProperty("response").GetProperty("status").GetInt32());
                break;
            case "Browser.downloadWillBegin":
                if (_download?.Begin(data.GetProperty("guid").GetString()!, data.GetProperty("suggestedFilename").GetString()) == false)
                    _ = CancelDownloadAsync(data.GetProperty("guid").GetString()!);
                break;
            case "Browser.downloadProgress":
                if (_download?.Progress(data.GetProperty("guid").GetString()!, data.GetProperty("receivedBytes").GetDouble(), data.GetProperty("state").GetString()!) == false)
                    _ = CancelDownloadAsync(data.GetProperty("guid").GetString()!);
                break;
        }
    }

    private BrowserPage? Find(string? session)
    {
        lock (_gate)
            return _open.Find(page => page.Session == session);
    }

    private async Task AttachAsync(string target)
    {
        try
        {
            var ct = _closing.Token;
            var session = (await SendAsync("Target.attachToTarget", new { targetId = target, flatten = true }, ct)).GetProperty("sessionId").GetString()!;
            var page = new BrowserPage(_connection, target, session, _width, _height);
            // Listed first: the answer of the site can arrive while the page is being set up.
            lock (_gate)
                _open.Add(page);
            await page.PrepareAsync(ct);
            _first.TrySetResult();
        }
        catch (Exception error) when (error is DevToolsException or OperationCanceledException or ObjectDisposedException)
        {
            lock (_gate)
                _open.RemoveAll(page => page.Id == target);
        }
    }

    private async Task AnswerDialogAsync(string? session, bool accept)
    {
        try
        {
            await _connection.SendAsync("Page.handleJavaScriptDialog", new { accept }, session, _closing.Token);
        }
        catch (Exception error) when (error is DevToolsException or OperationCanceledException or ObjectDisposedException)
        {
            // The page went away with its box.
        }
    }

    private async Task CancelDownloadAsync(string guid)
    {
        try
        {
            await SendAsync("Browser.cancelDownload", new { guid }, _closing.Token);
        }
        catch (Exception error) when (error is DevToolsException or OperationCanceledException or ObjectDisposedException)
        {
            // It ended on its own; the file is thrown away with the folder.
        }
    }
}

internal sealed class BrowserDownload(string folder, int maxBytes, Func<Task> close) : IAsyncDisposable
{
    private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile string? _guid;

    private string? _name;

    public bool WasRejected { get; private set; }

    /// <summary>False for a second file: only the one that was asked for is kept.</summary>
    public bool Begin(string guid, string? name)
    {
        if (_guid is not null)
            return _guid == guid;
        _name = name;
        _guid = guid;
        return true;
    }

    public bool Progress(string guid, double received, string state)
    {
        if (_guid != guid)
            return state != "inProgress";
        if (received > maxBytes)
        {
            WasRejected = true;
            _ended.TrySetResult(false);
            return state != "inProgress";
        }

        if (state == "completed")
            _ended.TrySetResult(true);
        else if (state == "canceled")
            _ended.TrySetResult(false);
        return true;
    }

    public async Task<(string? Path, string? Name)> WaitAsync(TimeSpan patience, CancellationToken ct)
    {
        try
        {
            return await _ended.Task.WaitAsync(patience, ct) ? (Path.Combine(folder, _guid!), _name) : default;
        }
        catch (TimeoutException)
        {
            return default;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await close();
        }
        catch (Exception error) when (error is DevToolsException or OperationCanceledException or ObjectDisposedException)
        {
            // The browser is over, and its folder with it.
        }
    }
}
