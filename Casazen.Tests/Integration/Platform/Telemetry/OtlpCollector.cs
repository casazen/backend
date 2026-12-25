using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Casazen.Tests.Integration.Platform.Telemetry;

/// <summary>The other end of the wire: it keeps the bytes the application sends, so what left is looked at and not what the application says it sent.</summary>
internal sealed class OtlpCollector : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<(string Path, byte[] Body, string? Encoding)> _received = new();
    private readonly CancellationTokenSource _stop = new();

    public OtlpCollector()
    {
        Address = $"http://127.0.0.1:{FreePort()}";
        _listener.Prefixes.Add($"{Address}/");
        _listener.Start();
        _ = ListenAsync();
    }

    public string Address { get; }

    /// <summary>What it answers, for a destination that refuses.</summary>
    public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

    /// <summary>How long it takes to answer, for a destination that is slow.</summary>
    public TimeSpan Delay { get; set; }

    public int Requests => _received.Count;

    public IReadOnlyList<string> Encodings => [.. _received.Select(request => request.Encoding ?? "none").Distinct()];

    public IReadOnlyList<OtlpSpan> Spans => [.. Bodies("/v1/traces").SelectMany(OtlpReader.Spans)];

    public IReadOnlyList<OtlpPoint> Points => [.. Bodies("/v1/metrics").SelectMany(OtlpReader.Points)];

    public IReadOnlyList<OtlpLog> Logs => [.. Bodies("/v1/logs").SelectMany(OtlpReader.Logs)];

    /// <summary>Everything that arrived, as text: a word that must not leave is looked for wherever it could hide.</summary>
    public string Everything => string.Join('\n', _received.Select(request => Encoding.UTF8.GetString(request.Body)));

    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        if (!_listener.IsListening)
            return;

        _stop.Cancel();
        _listener.Close();
        _stop.Dispose();
    }

    private IEnumerable<byte[]> Bodies(string path) => _received.Where(request => request.Path == path).Select(request => request.Body);

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                _ = AnswerAsync(context);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            using var body = new MemoryStream();
            var encoding = context.Request.Headers["Content-Encoding"];
            await using (var content = encoding == "gzip" ? new GZipStream(context.Request.InputStream, CompressionMode.Decompress) : context.Request.InputStream)
                await content.CopyToAsync(body, _stop.Token);
            _received.Enqueue((context.Request.Url!.AbsolutePath, body.ToArray(), encoding));
            await Task.Delay(Delay, _stop.Token);
            context.Response.StatusCode = (int)Answer;
            context.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            // Who was sending has gone.
        }
    }
}
