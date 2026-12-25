using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Casazen.BrowserHost;

internal sealed class DevToolsException(string message) : Exception(message);

/// <summary>Speaks the DevTools protocol to one Chromium. What goes through can hold a password: nothing here writes a message to a log or to an exception.</summary>
internal sealed class DevToolsConnection : IAsyncDisposable
{
    private const int MaxMessageBytes = 64 * 1024 * 1024;

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private readonly ClientWebSocket _socket = new();

    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _waiting = new();

    private readonly SemaphoreSlim _sending = new(1, 1);

    private readonly CancellationTokenSource _closing = new();

    private Task _receiving = Task.CompletedTask;

    private int _last;

    public event Action<string?, string, JsonElement>? Received;

    public async Task ConnectAsync(Uri address, CancellationToken ct)
    {
        _socket.Options.Proxy = null;
        await _socket.ConnectAsync(address, ct);
        _receiving = ReceiveAsync();
    }

    public async Task<JsonElement> SendAsync(string method, object? parameters, string? session, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _last);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = answer;
        try
        {
            var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = JsonSerializer.SerializeToNode(parameters ?? new { }, JsonSerializerOptions.Web) };
            if (session is not null)
                message["sessionId"] = session;

            await _sending.WaitAsync(ct);
            try
            {
                await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, endOfMessage: true, ct);
            }
            catch (Exception error) when (error is WebSocketException or InvalidOperationException)
            {
                throw new DevToolsException($"{method}: the browser is gone");
            }
            finally
            {
                _sending.Release();
            }

            return await answer.Task.WaitAsync(CommandTimeout, ct);
        }
        catch (TimeoutException)
        {
            throw new DevToolsException($"{method}: no answer");
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        _socket.Abort();
        await _receiving;
        _socket.Dispose();
        _sending.Dispose();
        _closing.Dispose();
    }

    private async Task ReceiveAsync()
    {
        var chunk = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var part = await _socket.ReceiveAsync(chunk.AsMemory(), _closing.Token);
                if (part.MessageType == WebSocketMessageType.Close || message.Length + part.Count > MaxMessageBytes)
                    break;
                message.Write(chunk, 0, part.Count);
                if (!part.EndOfMessage)
                    continue;

                using var document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                Deliver(document.RootElement.Clone());
                message.SetLength(0);
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            // The browser ended: whoever waits learns it below.
        }

        foreach (var waiting in _waiting.Values)
            waiting.TrySetException(new DevToolsException("the browser is gone"));
    }

    private void Deliver(JsonElement message)
    {
        if (message.TryGetProperty("id", out var id))
        {
            if (!_waiting.TryGetValue(id.GetInt32(), out var waiting))
                return;
            if (message.TryGetProperty("error", out var error))
                waiting.TrySetException(new DevToolsException($"error {error.GetProperty("code").GetInt32()}"));
            else
                waiting.TrySetResult(message.GetProperty("result"));
            return;
        }

        var session = message.TryGetProperty("sessionId", out var from) ? from.GetString() : null;
        Received?.Invoke(session, message.GetProperty("method").GetString()!, message.GetProperty("params"));
    }
}
