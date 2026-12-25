using System.Net;
using System.Net.Sockets;
using System.Text;
using Casazen.Infrastructure.Http;

namespace Casazen.BrowserHost;

/// <summary>
/// The only way out of one browser: a SOCKS5 proxy on the loopback that connects to the approved sites and nowhere else. It resolves the names itself and connects to
/// the address it checked, so a page cannot reach the private network through a name that changes address between the check and the connection.
/// </summary>
internal sealed class EgressGate : IAsyncDisposable
{
    private const int HttpsPort = 443;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    private readonly CancellationTokenSource _closing = new();

    private readonly HashSet<string> _hosts;

    private readonly IReadOnlyDictionary<string, string> _localHosts;

    private readonly Task _accepting;

    public EgressGate(IEnumerable<string> hosts, IReadOnlyDictionary<string, string> localHosts)
    {
        _hosts = hosts.Select(host => host.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        _localHosts = localHosts;
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public static bool Matches(IEnumerable<string> rules, string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        return rules.Any(rule => rule.StartsWith("*.", StringComparison.Ordinal) ? host.EndsWith(rule[1..], StringComparison.Ordinal) : rule == host);
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        _listener.Stop();
        await _accepting;
        _closing.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_closing.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_closing.Token);
                _ = ServeAsync(client);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                if (_closing.IsCancellationRequested)
                    return;
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var closing = _closing.Token;
                var stream = client.GetStream();
                var (host, port) = await ReadRequestAsync(stream, closing);
                using var site = host is null ? null : await ConnectAsync(host, port, closing);
                if (site is null)
                {
                    await ReplyAsync(stream, 0x02, closing);
                    return;
                }

                await ReplyAsync(stream, 0x00, closing);
                await using var away = new NetworkStream(site, ownsSocket: false);
                using var ended = CancellationTokenSource.CreateLinkedTokenSource(closing);
                await Task.WhenAny(stream.CopyToAsync(away, ended.Token), away.CopyToAsync(stream, ended.Token));
                await ended.CancelAsync();
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The page or the site closed the connection.
            }
        }
    }

    private static async Task<(string? Host, int Port)> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[256];
        await stream.ReadExactlyAsync(buffer.AsMemory(0, 2), ct);
        if (buffer[0] != 5)
            return default;
        await stream.ReadExactlyAsync(buffer.AsMemory(0, buffer[1]), ct);
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);

        await stream.ReadExactlyAsync(buffer.AsMemory(0, 4), ct);
        // Only «connect to this name». An address in clear would skip the list of the approved sites.
        if (buffer[0] != 5 || buffer[1] != 1 || buffer[3] != 3)
            return default;

        await stream.ReadExactlyAsync(buffer.AsMemory(0, 1), ct);
        var length = buffer[0];
        await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
        var host = Encoding.ASCII.GetString(buffer, 0, length);
        await stream.ReadExactlyAsync(buffer.AsMemory(0, 2), ct);
        return (host, (buffer[0] << 8) | buffer[1]);
    }

    private async Task<Socket?> ConnectAsync(string host, int port, CancellationToken ct)
    {
        if (!Matches(_hosts, host))
            return null;

        if (_localHosts.TryGetValue(host, out var local) && IPEndPoint.TryParse(local, out var here))
            return await ConnectAsync(here, ct);

        if (port != HttpsPort || IPAddress.TryParse(host, out _))
            return null;

        foreach (var address in await Dns.GetHostAddressesAsync(host, ct))
        {
            if (!ExternalUrlPolicy.IsBlockedAddress(address) && await ConnectAsync(new IPEndPoint(address, port), ct) is { } socket)
                return socket;
        }

        return null;
    }

    private static async Task<Socket?> ConnectAsync(IPEndPoint point, CancellationToken ct)
    {
        var socket = new Socket(point.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(point, limit.Token);
            return socket;
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            socket.Dispose();
            return null;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static ValueTask ReplyAsync(NetworkStream stream, byte code, CancellationToken ct) =>
        stream.WriteAsync(new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
}
