using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;

namespace Casazen.BrowserHost;

internal sealed partial class BrowserSession
{
    private const int MaxStateBytes = 256 * 1024;

    private const int MaxTypedCharacters = 200;

    private static readonly Dictionary<string, (string Code, int VirtualKey, string? Text)> Keys = new(StringComparer.Ordinal)
    {
        ["Enter"] = ("Enter", 13, "\r"),
        ["Tab"] = ("Tab", 9, null),
        ["Backspace"] = ("Backspace", 8, null),
        ["Delete"] = ("Delete", 46, null),
        ["Escape"] = ("Escape", 27, null),
        ["ArrowLeft"] = ("ArrowLeft", 37, null),
        ["ArrowUp"] = ("ArrowUp", 38, null),
        ["ArrowRight"] = ("ArrowRight", 39, null),
        ["ArrowDown"] = ("ArrowDown", 40, null),
    };

    private async Task<PortalBrowserReply> DownloadAsync(PortalBrowserAction action, CancellationToken ct)
    {
        var most = Math.Min(action.MaxBytes ?? _options.MaxDownloadBytes, _options.MaxDownloadBytes);
        await using var download = await _pages.AllowOneDownloadAsync(_chromium.DownloadFolder, most, ct);
        return await OnElementAsync(action, async (frame, id) =>
        {
            _pages.PrepareDialog(action.AcceptDialog);
            if (!await PressAsync(frame, id, ct))
                return Failed(PortalBrowserErrors.NotFound);
            var (path, name) = await download.WaitAsync(Patience(action.TimeoutMs), ct);
            if (path is null)
                return Failed(download.WasRejected ? PortalBrowserErrors.DownloadRejected : PortalBrowserErrors.Timeout);

            var content = await File.ReadAllBytesAsync(path, ct);
            File.Delete(path);
            return content.Length <= most && FileKind.Of(content) is { } kind && (action.FileTypes.Count == 0 || action.FileTypes.Contains(kind.Name))
                ? Done with { File = new PortalFile(SafeName(name, kind.Name), kind.ContentType, content) }
                : Failed(PortalBrowserErrors.DownloadRejected);
        }, ct);
    }

    private static string SafeName(string? suggested, string extension)
    {
        var name = UnsafeCharacter().Replace(Path.GetFileNameWithoutExtension(suggested ?? string.Empty), "_").Trim('_', '.', ' ');
        return $"{(name.Length == 0 ? "documento" : name[..Math.Min(name.Length, 80)])}.{extension}";
    }

    private async Task<PortalBrowserReply> StateAsync(PortalBrowserAction action, CancellationToken ct)
    {
        var hosts = action.Hosts.Count == 0 ? _request.Hosts : [.. _request.Hosts.Intersect(action.Hosts, StringComparer.OrdinalIgnoreCase)];
        var cookies = (await _pages.SendAsync("Storage.getCookies", null, ct)).GetProperty("cookies").EnumerateArray()
            .Where(cookie => hosts.Any(host => Belongs(host, cookie.GetProperty("domain").GetString()!)));
        var storage = new JsonArray();
        foreach (var frame in (await ApprovedFramesAsync(_pages.Current, ct)).Where(frame => EgressGate.Matches(hosts, frame.Address!.Host)))
        {
            if (await frame.TryCallAsync("storage", ct) is { } area)
                storage.Add(JsonNode.Parse(area.GetRawText()));
        }

        var state = new JsonObject { ["cookies"] = new JsonArray([.. cookies.Select(cookie => JsonNode.Parse(cookie.GetRawText()))]), ["storage"] = storage }.ToJsonString();
        return state.Length > MaxStateBytes ? Failed(PortalBrowserErrors.InvalidAction) : Done with { State = state };
    }

    private async Task RestoreAsync(string state, CancellationToken ct)
    {
        if (state.Length > MaxStateBytes || JsonNode.Parse(state) is not JsonObject saved)
            throw new InvalidDataException("The saved state of the browser is not valid");

        var cookies = new JsonArray();
        foreach (var cookie in saved["cookies"]!.AsArray().OfType<JsonObject>())
        {
            var copy = new JsonObject();
            foreach (var member in new[] { "name", "value", "domain", "path", "secure", "httpOnly", "sameSite" })
            {
                if (cookie[member] is { } value)
                    copy[member] = value.DeepClone();
            }

            if (cookie["expires"]?.GetValue<double>() is > 0 and var expires)
                copy["expires"] = expires;
            cookies.Add(copy);
        }

        if (cookies.Count > 0)
            await _pages.SendAsync("Storage.setCookies", new { cookies }, ct);
        if (saved["storage"] is JsonArray { Count: > 0 } storage)
            await _pages.Current.SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source = RestoreScript(storage) }, ct);
    }

    // The browser is new, so its storage is empty only the first time a site opens: after that the site's own changes win.
    private static string RestoreScript(JsonArray storage) => $$"""
        (() => {
          const saved = {{storage.ToJsonString()}}.find(area => area.origin === location.origin);
          if (!saved) return;
          for (const [area, values] of [[localStorage, saved.local], [sessionStorage, saved.session]]) {
            if (area.length === 0) for (const [name, value] of Object.entries(values)) area.setItem(name, value);
          }
        })();
        """;

    private static bool Belongs(string host, string domain)
    {
        domain = domain.TrimStart('.');
        return host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<PortalBrowserReply> FrameAsync(CancellationToken ct)
    {
        var page = _pages.Current;
        var top = await page.TopAsync(ct);
        if (Obstacle(top) is PortalBrowserErrors.HostNotAllowed)
            return Failed(PortalBrowserErrors.HostNotAllowed);

        var picture = await page.SendAsync("Page.captureScreenshot", new { format = "jpeg", quality = 60 }, ct);
        return Done with { Image = picture.GetProperty("data").GetBytesFromBase64(), Width = page.Width, Height = page.Height, Host = top.Address?.Host };
    }

    private async Task<PortalBrowserReply> PointerAsync(PortalBrowserAction action, CancellationToken ct)
    {
        if (action.X is not (>= 0 and <= 1) || action.Y is not (>= 0 and <= 1))
            return Failed(PortalBrowserErrors.InvalidAction);

        var page = _pages.Current;
        _pages.PrepareDialog(accept: true);
        await page.ClickAsync(action.X * page.Width, action.Y * page.Height, ct);
        return Done;
    }

    private async Task<PortalBrowserReply> TypeAsync(PortalBrowserAction action, CancellationToken ct)
    {
        if (action.Value is not { Length: > 0 and <= MaxTypedCharacters } text || !IsApproved((await _pages.Current.TopAsync(ct)).Address))
            return Failed(PortalBrowserErrors.InvalidAction);

        await _pages.Current.SendAsync("Input.insertText", new { text }, ct);
        return Done;
    }

    private async Task<PortalBrowserReply> KeyAsync(PortalBrowserAction action, CancellationToken ct)
    {
        if (action.Value is not { } name || !Keys.TryGetValue(name, out var key))
            return Failed(PortalBrowserErrors.InvalidAction);

        var page = _pages.Current;
        var stroke = new { key = name, code = key.Code, windowsVirtualKeyCode = key.VirtualKey, nativeVirtualKeyCode = key.VirtualKey };
        await page.SendAsync("Input.dispatchKeyEvent", new { type = key.Text is null ? "rawKeyDown" : "keyDown", stroke.key, stroke.code, stroke.windowsVirtualKeyCode, stroke.nativeVirtualKeyCode, text = key.Text ?? string.Empty }, ct);
        await page.SendAsync("Input.dispatchKeyEvent", new { type = "keyUp", stroke.key, stroke.code, stroke.windowsVirtualKeyCode, stroke.nativeVirtualKeyCode }, ct);
        return Done;
    }

    private async Task<PortalBrowserReply> ScrollAsync(PortalBrowserAction action, CancellationToken ct)
    {
        if (action.Y is not (>= -1 and <= 1))
            return Failed(PortalBrowserErrors.InvalidAction);

        var page = _pages.Current;
        await page.SendAsync("Input.dispatchMouseEvent", new { type = "mouseWheel", x = page.Width / 2, y = page.Height / 2, deltaX = 0, deltaY = action.Y * page.Height }, ct);
        return Done;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}\-_. ]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeCharacter();
}
