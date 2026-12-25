using System.Text.Json;

namespace Casazen.BrowserHost;

/// <param name="Unreachable">The address the browser could not open, when it shows its own error page.</param>
/// <param name="Status">The answer of the site for the page shown, when it came during this session.</param>
internal sealed record BrowserTop(Uri? Address, Uri? Unreachable, int? Status);

/// <summary>One window. Its frames are read again at every use, because the site changes them when it likes.</summary>
internal sealed class BrowserPage(DevToolsConnection connection, string id, string session, int width, int height)
{
    private const string WorldName = "casazen";

    private static readonly string Helper = ReadHelper();

    private readonly Dictionary<string, (string Loader, int Context)> _worlds = new(StringComparer.Ordinal);

    private int _status;

    public string Id => id;

    public string Session => session;

    public int Width => width;

    public int Height => height;

    public Task<JsonElement> SendAsync(string method, object? parameters, CancellationToken ct) => connection.SendAsync(method, parameters, session, ct);

    public async Task PrepareAsync(CancellationToken ct)
    {
        await SendAsync("Page.enable", null, ct);
        // Only the status of the answers is of use: no body and no posted data stays in the buffers of the protocol.
        await SendAsync("Network.enable", new { maxTotalBufferSize = 0, maxResourceBufferSize = 0, maxPostDataSize = 0 }, ct);
        await SendAsync("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor = 1, mobile = width < 600 }, ct);
        await SendAsync("Emulation.setFocusEmulationEnabled", new { enabled = true }, ct);
        await SendAsync("Emulation.setTimezoneOverride", new { timezoneId = "Europe/Rome" }, ct);
    }

    public void ForgetAnswer() => Volatile.Write(ref _status, 0);

    public void Answered(string frame, int status)
    {
        // The main frame of a window has the name of the window.
        if (frame == id)
            Volatile.Write(ref _status, status);
    }

    public async Task<BrowserTop> TopAsync(CancellationToken ct)
    {
        var frame = (await SendAsync("Page.getFrameTree", null, ct)).GetProperty("frameTree").GetProperty("frame");
        var unreachable = frame.TryGetProperty("unreachableUrl", out var failed) && Uri.TryCreate(failed.GetString(), UriKind.Absolute, out var wanted) ? wanted : null;
        var status = Volatile.Read(ref _status);
        return new BrowserTop(WebAddress(frame.GetProperty("url").GetString()), unreachable, status == 0 ? null : status);
    }

    public async Task<bool> IsLoadedAsync(CancellationToken ct)
    {
        var state = await SendAsync("Runtime.evaluate", new { expression = "document.readyState", returnByValue = true }, ct);
        return state.GetProperty("result").TryGetProperty("value", out var value) && value.GetString() is "interactive" or "complete";
    }

    public async Task<IReadOnlyList<BrowserFrame>> FramesAsync(CancellationToken ct)
    {
        var frames = new List<BrowserFrame>();
        Collect((await SendAsync("Page.getFrameTree", null, ct)).GetProperty("frameTree"), null, frames);
        return frames;
    }

    /// <summary>The helper of this program in the frame, in a world of its own: the page can neither see it nor change it.</summary>
    public async Task<int> WorldAsync(BrowserFrame frame, CancellationToken ct)
    {
        if (_worlds.TryGetValue(frame.Id, out var known) && known.Loader == frame.Loader)
            return known.Context;

        var world = await SendAsync("Page.createIsolatedWorld", new { frameId = frame.Id, worldName = WorldName }, ct);
        var context = world.GetProperty("executionContextId").GetInt32();
        await SendAsync("Runtime.evaluate", new { expression = Helper, contextId = context }, ct);
        _worlds[frame.Id] = (frame.Loader, context);
        return context;
    }

    public void ForgetWorld(BrowserFrame frame) => _worlds.Remove(frame.Id);

    public async Task ClickAsync(double x, double y, CancellationToken ct)
    {
        await SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct);
        await SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }, ct);
        await SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, ct);
    }

    private void Collect(JsonElement tree, Uri? parent, List<BrowserFrame> frames)
    {
        var frame = tree.GetProperty("frame");
        var url = frame.GetProperty("url").GetString();
        // An empty frame belongs to the page that made it.
        var address = url is "about:blank" or "about:srcdoc" or "" ? parent : WebAddress(url);
        frames.Add(new BrowserFrame(this, frame.GetProperty("id").GetString()!, frame.GetProperty("loaderId").GetString()!, address));
        if (!tree.TryGetProperty("childFrames", out var children))
            return;
        foreach (var child in children.EnumerateArray())
            Collect(child, address, frames);
    }

    private static Uri? WebAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp) ? address : null;

    private static string ReadHelper()
    {
        using var stream = typeof(BrowserPage).Assembly.GetManifestResourceStream("page.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal sealed record BrowserFrame(BrowserPage Page, string Id, string Loader, Uri? Address)
{
    public async Task<T> CallAsync<T>(string function, CancellationToken ct, params object[] arguments) =>
        (await CallAsync(function, arguments, ct)).Deserialize<T>(JsonSerializerOptions.Web)!;

    /// <summary>Null when the frame changed page in the meantime.</summary>
    public async Task<JsonElement?> TryCallAsync(string function, CancellationToken ct, params object[] arguments)
    {
        try
        {
            return await CallAsync(function, arguments, ct);
        }
        catch (DevToolsException)
        {
            Page.ForgetWorld(this);
            return null;
        }
    }

    public async Task<string> ElementAsync(string id, CancellationToken ct)
    {
        var result = await Page.SendAsync("Runtime.callFunctionOn", new
        {
            functionDeclaration = "id => casazenPage.element(id)",
            executionContextId = await Page.WorldAsync(this, ct),
            arguments = new[] { new { value = id } },
        }, ct);
        return result.GetProperty("result").TryGetProperty("objectId", out var element) ? element.GetString()! : throw new DevToolsException("the element is gone");
    }

    private async Task<JsonElement> CallAsync(string function, object[] arguments, CancellationToken ct)
    {
        var result = await Page.SendAsync("Runtime.callFunctionOn", new
        {
            functionDeclaration = $"(...all) => casazenPage.{function}(...all)",
            executionContextId = await Page.WorldAsync(this, ct),
            arguments = arguments.Select(value => new { value }).ToArray(),
            returnByValue = true,
        }, ct);
        if (result.TryGetProperty("exceptionDetails", out _))
            throw new DevToolsException($"{function} failed in the page");
        return result.GetProperty("result").TryGetProperty("value", out var answer) ? answer : default;
    }
}
