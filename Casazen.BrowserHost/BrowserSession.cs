using System.Diagnostics;
using System.Text.Json;
using Casazen.Core.Agents.Models;

namespace Casazen.BrowserHost;

/// <summary>One browser at work on one portal. It does one action at a time and only on the approved sites.</summary>
internal sealed partial class BrowserSession : IAsyncDisposable
{
    private const int MaxSeconds = 60;

    private const int MaxRefs = 600;

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(150);

    // A page that is loading can look like a refusal for a moment.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    private readonly PortalBrowserSession _request;

    private readonly BrowserHostOptions _options;

    private readonly EgressGate _gate;

    private readonly SemaphoreSlim _turn = new(1, 1);

    private readonly CancellationTokenSource _closing = new();

    private readonly Dictionary<string, (BrowserPage Page, string Frame, string Loader, string Id)> _refs = new(StringComparer.Ordinal);

    private readonly long _opened = Stopwatch.GetTimestamp();

    private long _used = Stopwatch.GetTimestamp();

    private ChromiumProcess _chromium = null!;

    private BrowserPages _pages = null!;

    private int _closed;

    private BrowserSession(PortalBrowserSession request, BrowserHostOptions options)
    {
        _request = request;
        _options = options;
        _gate = new EgressGate(request.Hosts.Concat(request.ResourceHosts), options.LocalHosts);
    }

    public bool IsOver =>
        _closed == 1
        || _chromium.HasExited
        || Stopwatch.GetElapsedTime(_opened) > Limit(_request.MaxSeconds, _options.MaxSessionSeconds)
        || Stopwatch.GetElapsedTime(Volatile.Read(ref _used)) > Limit(_request.IdleSeconds, _options.MaxIdleSeconds);

    public static async Task<BrowserSession> OpenAsync(PortalBrowserSession request, BrowserHostOptions options, string folder, CancellationToken ct)
    {
        var session = new BrowserSession(request, options);
        try
        {
            (session._chromium, var devTools) = await ChromiumProcess.StartAsync(options, folder, session._gate.Port, ct);
            session._pages = await BrowserPages.ConnectAsync(devTools, request.Width ?? 1280, request.Height ?? 900, ct);
            if (request.State is { } state)
                await session.RestoreAsync(state, ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public async Task<PortalBrowserReply> ActAsync(PortalBrowserAction action, CancellationToken ct)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        both.CancelAfter(TimeSpan.FromSeconds(MaxSeconds + 30));
        await _turn.WaitAsync(both.Token);
        try
        {
            Volatile.Write(ref _used, Stopwatch.GetTimestamp());
            return await DoAsync(action, both.Token);
        }
        catch (DevToolsException)
        {
            return new PortalBrowserReply(false, _chromium.HasExited ? PortalBrowserErrors.SessionGone : PortalBrowserErrors.BrowserFailed);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            return new PortalBrowserReply(false, PortalBrowserErrors.SessionGone);
        }
        finally
        {
            Volatile.Write(ref _used, Stopwatch.GetTimestamp());
            _turn.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1)
            return;

        await _closing.CancelAsync();
        if (_pages is not null)
            await _pages.DisposeAsync();
        if (_chromium is not null)
            await _chromium.DisposeAsync();
        await _gate.DisposeAsync();
    }

    private static TimeSpan Limit(int asked, int most) => TimeSpan.FromSeconds(Math.Clamp(asked, 10, most));

    private Task<PortalBrowserReply> DoAsync(PortalBrowserAction action, CancellationToken ct) => action.Kind switch
    {
        PortalBrowserActions.Open => OpenAsync(action, ct),
        PortalBrowserActions.Wait => WaitAsync(action.Expect, action.TimeoutMs, ct),
        PortalBrowserActions.Fill => FillAsync(action, ct),
        PortalBrowserActions.Click => ClickAsync(action, ct),
        PortalBrowserActions.Select => OnElementAsync(action, async (at, id) =>
            await at.CallAsync<bool>("choose", ct, id, action.Value ?? string.Empty) ? Done : Failed(PortalBrowserErrors.NotFound), ct),
        PortalBrowserActions.Check => CheckAsync(action, ct),
        PortalBrowserActions.Read => OnElementAsync(action, async (at, id) => Done with { Text = await at.CallAsync<string>("text", ct, id) }, ct),
        PortalBrowserActions.Table => OnElementAsync(action, async (at, id) => Done with { Rows = await at.CallAsync<string[][]>("rows", ct, id) }, ct),
        PortalBrowserActions.Download => DownloadAsync(action, ct),
        PortalBrowserActions.Outline => OutlineAsync(ct),
        PortalBrowserActions.State => StateAsync(action, ct),
        PortalBrowserActions.Frame => FrameAsync(ct),
        PortalBrowserActions.Pointer => PointerAsync(action, ct),
        PortalBrowserActions.Type => TypeAsync(action, ct),
        PortalBrowserActions.Key => KeyAsync(action, ct),
        PortalBrowserActions.Scroll => ScrollAsync(action, ct),
        _ => Task.FromResult(Failed(PortalBrowserErrors.InvalidAction)),
    };

    private static PortalBrowserReply Done { get; } = new(true);

    private static PortalBrowserReply Failed(string error) => new(false, error);

    private bool IsApproved(Uri? address) =>
        address is not null && EgressGate.Matches(_request.Hosts, address.Host) && (address.Scheme == Uri.UriSchemeHttps || IsLocal(address));

    private bool IsLocal(Uri address) => address.Scheme == Uri.UriSchemeHttp && _options.LocalHosts.ContainsKey(address.Host);

    private async Task<PortalBrowserReply> OpenAsync(PortalBrowserAction action, CancellationToken ct)
    {
        if (!Uri.TryCreate(action.Url, UriKind.Absolute, out var address) || !IsApproved(address))
            return Failed(PortalBrowserErrors.HostNotAllowed);

        var page = _pages.Current;
        page.ForgetAnswer();
        await page.SendAsync("Page.navigate", new { url = address.AbsoluteUri }, ct);
        return action.Expect.Count > 0 ? await WaitAsync(action.Expect, action.TimeoutMs, ct) : await SettleAsync(action.TimeoutMs, ct);
    }

    /// <summary>Waits until the page is loaded, and says what stands in the way.</summary>
    private async Task<PortalBrowserReply> SettleAsync(int timeoutMs, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Patience(timeoutMs))
        {
            var top = await _pages.Current.TopAsync(ct);
            if (Obstacle(top) is { } obstacle)
                return Failed(obstacle);
            if (IsApproved(top.Address) && await _pages.Current.IsLoadedAsync(ct))
            {
                var look = await LookAsync([], ct);
                return Done with { Captcha = look.Captcha, Host = top.Address!.Host };
            }

            await Task.Delay(Pause, ct);
        }

        return Failed(PortalBrowserErrors.Timeout);
    }

    private async Task<PortalBrowserReply> WaitAsync(IReadOnlyList<PortalExpectation> expected, int timeoutMs, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var patience = Patience(timeoutMs);
        TimeSpan? blocked = null;
        while (true)
        {
            var top = await _pages.Current.TopAsync(ct);
            var look = await LookAsync(expected, ct);
            if (look.Matched is { } matched)
                return Done with { Matched = matched, Captcha = look.Captcha, Host = top.Address?.Host };

            var obstacle = Obstacle(top) ?? (look.Captcha ? PortalBrowserErrors.Captcha : null);
            if (obstacle is null)
                blocked = null;
            else if (watch.Elapsed - (blocked ??= watch.Elapsed) > Grace || watch.Elapsed > patience)
                return Failed(obstacle) with { Captcha = look.Captcha };

            if (watch.Elapsed > patience)
                return Failed(PortalBrowserErrors.Timeout) with { Host = top.Address?.Host };
            await Task.Delay(Pause, ct);
        }
    }

    private static TimeSpan Patience(int timeoutMs) => TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, MaxSeconds * 1000));

    private string? Obstacle(BrowserTop top)
    {
        if (top.Unreachable is { } unreachable)
            return IsApproved(unreachable) ? PortalBrowserErrors.SiteDown : PortalBrowserErrors.HostNotAllowed;
        if (top.Address is null)
            return null;
        if (!IsApproved(top.Address))
            return PortalBrowserErrors.HostNotAllowed;
        return top.Status switch
        {
            401 or 403 or 407 or 429 => PortalBrowserErrors.Refused,
            >= 500 => PortalBrowserErrors.SiteDown,
            _ => null,
        };
    }

    private async Task<(string? Matched, bool Captcha)> LookAsync(IReadOnlyList<PortalExpectation> expected, CancellationToken ct)
    {
        var page = _pages.Current;
        var top = await page.TopAsync(ct);
        var captcha = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var expectation in expected.Where(expectation => expectation.Any.Any(locator => IsAt(top, locator))))
            seen.Add(expectation.Name);

        var onPage = expected
            .Select(expectation => new { name = expectation.Name, any = expectation.Any.Where(locator => PortalLocatorKinds.OfAnElement.Contains(locator.By)).ToList() })
            .Where(expectation => expectation.any.Count > 0)
            .ToList();
        foreach (var frame in await ApprovedFramesAsync(page, ct))
        {
            if (await frame.TryCallAsync("look", ct, onPage) is not { } look)
                continue;
            captcha |= look.GetProperty("captcha").GetBoolean();
            foreach (var name in look.GetProperty("matched").EnumerateArray())
                seen.Add(name.GetString()!);
        }

        // In the order of the card: «rejected» comes before «signed in», which an old page can still show.
        return (expected.FirstOrDefault(expectation => seen.Contains(expectation.Name))?.Name, captcha);
    }

    private bool IsAt(BrowserTop top, PortalLocator locator) => locator.By switch
    {
        PortalLocatorKinds.Path => top.Address is { } address && address.AbsolutePath.Contains(locator.Value, StringComparison.OrdinalIgnoreCase),
        PortalLocatorKinds.Host => top.Address is { } address && address.Host.Equals(locator.Value, StringComparison.OrdinalIgnoreCase),
        PortalLocatorKinds.Dialog => _pages.LastDialog?.Contains(locator.Value, StringComparison.OrdinalIgnoreCase) == true,
        _ => false,
    };

    private async Task<IReadOnlyList<BrowserFrame>> ApprovedFramesAsync(BrowserPage page, CancellationToken ct) =>
        [.. (await page.FramesAsync(ct)).Where(frame => IsApproved(frame.Address))];

    /// <summary>The one element the locators name. Two that fit are as bad as none: the page is not the one of the card.</summary>
    private async Task<(BrowserFrame? Frame, string Id, string? Error)> LocateAsync(PortalBrowserAction action, CancellationToken ct)
    {
        if (Obstacle(await _pages.Current.TopAsync(ct)) is PortalBrowserErrors.HostNotAllowed)
            return (null, string.Empty, PortalBrowserErrors.HostNotAllowed);
        if (action.Target.Count == 0 || action.Target.Any(locator => !PortalLocatorKinds.OfAnElement.Contains(locator.By)))
            return (null, string.Empty, PortalBrowserErrors.InvalidAction);

        if (action.Target is [{ By: PortalLocatorKinds.Ref } byRef])
            return await LocateRefAsync(byRef.Value, ct);

        var watch = Stopwatch.StartNew();
        while (true)
        {
            var frames = await ApprovedFramesAsync(_pages.Current, ct);
            foreach (var locator in action.Target)
            {
                var found = new List<(BrowserFrame Frame, string Id)>();
                foreach (var frame in frames)
                {
                    if (await frame.TryCallAsync("locate", ct, new List<PortalLocator> { locator }) is not { } result)
                        continue;
                    var count = result.GetProperty("count").GetInt32();
                    if (count > 1)
                        return (null, string.Empty, PortalBrowserErrors.Ambiguous);
                    if (count == 1)
                        found.Add((frame, result.GetProperty("id").GetString()!));
                }

                if (found.Count > 1)
                    return (null, string.Empty, PortalBrowserErrors.Ambiguous);
                if (found is [var only])
                    return (only.Frame, only.Id, null);
            }

            if (watch.Elapsed > Patience(action.TimeoutMs))
                return (null, string.Empty, PortalBrowserErrors.NotFound);
            await Task.Delay(Pause, ct);
        }
    }

    private async Task<(BrowserFrame? Frame, string Id, string? Error)> LocateRefAsync(string name, CancellationToken ct)
    {
        if (!_refs.TryGetValue(name, out var known) || known.Page != _pages.Current)
            return (null, string.Empty, PortalBrowserErrors.NotFound);

        var frame = (await ApprovedFramesAsync(known.Page, ct)).FirstOrDefault(frame => frame.Id == known.Frame && frame.Loader == known.Loader);
        var found = frame is null ? null : await frame.TryCallAsync("locate", ct, new List<PortalLocator> { new(PortalLocatorKinds.Ref, known.Id) });
        return found?.GetProperty("count").GetInt32() == 1
            ? (frame, found.Value.GetProperty("id").GetString()!, null)
            : (null, string.Empty, PortalBrowserErrors.NotFound);
    }

    private async Task<PortalBrowserReply> OnElementAsync(PortalBrowserAction action, Func<BrowserFrame, string, Task<PortalBrowserReply>> act, CancellationToken ct)
    {
        var (frame, id, error) = await LocateAsync(action, ct);
        return frame is null ? Failed(error!) : await act(frame, id);
    }

    private Task<PortalBrowserReply> FillAsync(PortalBrowserAction action, CancellationToken ct) => OnElementAsync(action, async (frame, id) =>
    {
        if (action.Value is not { } value)
            return Failed(PortalBrowserErrors.InvalidAction);

        var field = await frame.CallAsync<PageField>("field", ct, id);
        if (field.Tag is not ("INPUT" or "TEXTAREA") || field.Locked)
            return Failed(PortalBrowserErrors.NotFound);
        if (action.Secret is { } secret && !MayType(secret, frame, field))
            return Failed(PortalBrowserErrors.SecretNotAllowed);
        // Without a declared secret nothing goes into a password field: the card, or the model behind it, picked the wrong one.
        if (action.Secret is null && field.Type == "password")
            return Failed(PortalBrowserErrors.SecretNotAllowed);

        if (field.Type is "date" or "month" or "week" or "time" or "datetime-local" or "color" or "range")
            return await frame.CallAsync<bool>("assign", ct, id, value) ? Done : Failed(PortalBrowserErrors.InvalidAction);

        await frame.CallAsync<bool>("empty", ct, id);
        if (value.Length == 0)
            return await frame.CallAsync<bool>("assign", ct, id, value) ? Done : Failed(PortalBrowserErrors.InvalidAction);
        await frame.Page.SendAsync("Input.insertText", new { text = value }, ct);
        return await frame.CallAsync<bool>("typed", ct, id, value.Length) || await frame.CallAsync<bool>("assign", ct, id, value)
            ? Done
            : Failed(PortalBrowserErrors.InvalidAction);
    }, ct);

    private bool MayType(string secret, BrowserFrame frame, PageField field)
    {
        var address = frame.Address!;
        if (!EgressGate.Matches(_request.SecretHosts, address.Host) || (address.Scheme != Uri.UriSchemeHttps && !IsLocal(address)))
            return false;

        return secret switch
        {
            PortalSecretKinds.Password => field.Type == "password",
            PortalSecretKinds.User => field.Type is "text" or "email" or "tel" or "number",
            PortalSecretKinds.Code => field.Type is "text" or "tel" or "number" or "password",
            _ => false,
        };
    }

    private Task<PortalBrowserReply> ClickAsync(PortalBrowserAction action, CancellationToken ct) => OnElementAsync(action, async (frame, id) =>
    {
        _pages.PrepareDialog(action.AcceptDialog);
        return await PressAsync(frame, id, ct) ? Done : Failed(PortalBrowserErrors.NotFound);
    }, ct);

    private Task<PortalBrowserReply> CheckAsync(PortalBrowserAction action, CancellationToken ct) => OnElementAsync(action, async (frame, id) =>
    {
        var wanted = action.Value != "false";
        if (await frame.CallAsync<bool>("checked", ct, id) != wanted)
            await PressAsync(frame, id, ct);
        return await frame.CallAsync<bool>("checked", ct, id) == wanted ? Done : Failed(PortalBrowserErrors.NotFound);
    }, ct);

    private static async Task<bool> PressAsync(BrowserFrame frame, string id, CancellationToken ct)
    {
        var element = await frame.ElementAsync(id, ct);
        await frame.Page.SendAsync("DOM.scrollIntoViewIfNeeded", new { objectId = element }, ct);
        if (!await frame.CallAsync<bool>("reachable", ct, id))
            return false;

        var quads = (await frame.Page.SendAsync("DOM.getContentQuads", new { objectId = element }, ct)).GetProperty("quads");
        if (quads.GetArrayLength() == 0)
            return false;
        var quad = quads[0].EnumerateArray().Select(value => value.GetDouble()).ToArray();
        await frame.Page.ClickAsync((quad[0] + quad[2] + quad[4] + quad[6]) / 4, (quad[1] + quad[3] + quad[5] + quad[7]) / 4, ct);
        return true;
    }

    private async Task<PortalBrowserReply> OutlineAsync(CancellationToken ct)
    {
        var page = _pages.Current;
        if (Obstacle(await page.TopAsync(ct)) is { } obstacle)
            return Failed(obstacle);

        _refs.Clear();
        var title = string.Empty;
        var text = new List<string>();
        var items = new List<PortalOutlineItem>();
        var captcha = false;
        foreach (var frame in await ApprovedFramesAsync(page, ct))
        {
            if (await frame.TryCallAsync("outline", ct) is not { } outline)
                continue;
            if (title.Length == 0)
                title = outline.GetProperty("title").GetString() ?? string.Empty;
            text.Add(outline.GetProperty("text").GetString() ?? string.Empty);
            foreach (var item in outline.GetProperty("items").EnumerateArray().Take(MaxRefs - items.Count))
            {
                var name = $"r{items.Count + 1}";
                _refs[name] = (page, frame.Id, frame.Loader, item.GetProperty("ref").GetString()!);
                items.Add(new PortalOutlineItem(name, item.GetProperty("role").GetString()!, item.GetProperty("name").GetString() ?? string.Empty, item.GetProperty("type").GetString()));
            }

            captcha |= (await frame.TryCallAsync("look", ct, new List<object>()))?.GetProperty("captcha").GetBoolean() == true;
        }

        return Done with { Outline = new PortalOutline(title, string.Join('\n', text), items), Captcha = captcha };
    }

    private sealed record PageField(string Tag, string Type, bool Locked);
}
