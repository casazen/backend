extern alias BrowserHost;

using System.Net;
using System.Net.Sockets;
using System.Text;
using BrowserHost::Casazen.BrowserHost;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Portals;

public class BrowserHostTests
{
    private static readonly Dictionary<string, string> Nowhere = [];

    [Fact]
    public void Keeper_InsideAnotherProgram_DoesNotNeedAFileThatCanRun()
    {
        var program = BrowserKeeper.Command("/tmp/x", TimeSpan.FromSeconds(60), "/usr/bin/chromium", []);

        Assert.Equal("dotnet", Path.GetFileName(program.FileName));
        Assert.Equal("Casazen.BrowserHost.dll", Path.GetFileName(program.ArgumentList[0]));
        Assert.Equal(BrowserKeeper.Mode, program.ArgumentList[1]);
    }

    [Theory]
    [InlineData("[1:1:ERROR:zygote_host_impl_linux.cc:118] Running as root without --no-sandbox is not supported.", "user of its own")]
    [InlineData("[1:1:FATAL:zygote_host_impl_linux.cc:145] No usable sandbox! If you are running on Ubuntu 23.10+", "SYS_ADMIN")]
    [InlineData("[1:1:FATAL:setuid_sandbox_host.cc:172] The SUID sandbox helper binary was found, but is not configured correctly.", "SYS_ADMIN")]
    [InlineData("The setuid sandbox is not running as root. Common causes:", "SYS_ADMIN")]
    [InlineData("Failed to move to new namespace: PID namespaces supported, Network namespace supported, but failed: errno = Operation not permitted", "SYS_ADMIN")]
    [InlineData("chromium: error while loading shared libraries: libnss3.so: cannot open shared object file", "library")]
    public void Start_ThatFails_IsSaidFromWhatChromiumWrites(string output, string reason) =>
        Assert.Contains(reason, BrowserStartFailures.Say((int)BrowserStartFailures.In(output)!), StringComparison.Ordinal);

    [Fact]
    public void Start_ThatFailsForAnUnknownReason_SaysOnlyTheCode()
    {
        Assert.Null(BrowserStartFailures.In("[1:1:ERROR:dbus/bus.cc:405] Failed to connect to the bus: https://portale.test/?chiave=segreta"));
        Assert.Equal("Chromium ended at once with code 133", BrowserStartFailures.Say(133));
    }

    [Fact]
    public void Keeper_ThatCannotRun_IsSaid() =>
        Assert.Equal("the keeper of Chromium cannot run: Permission denied (13)", BrowserStartFailures.SayKeeper(13));

    [Theory]
    [InlineData("portale.test", true)]
    [InlineData("PORTALE.TEST.", true)]
    [InlineData("cdn.risorse.test", true)]
    [InlineData("risorse.test", false)]
    [InlineData("finto-risorse.test", false)]
    [InlineData("portale.test.example.com", false)]
    [InlineData("altro.portale.test", false)]
    public void Gate_KnowsItsSites(string host, bool known) => Assert.Equal(known, EgressGate.Matches(["portale.test", "*.risorse.test"], host));

    [Fact]
    public async Task Gate_OpensOnlyTheApprovedSitesByName()
    {
        using var site = new TcpListener(IPAddress.Loopback, 0);
        site.Start();
        var port = ((IPEndPoint)site.LocalEndpoint).Port;
        await using var gate = new EgressGate(["portale.test", "localhost", "127.0.0.1"], new Dictionary<string, string> { ["portale.test"] = $"127.0.0.1:{port}" });

        Assert.Equal(0, await AskAsync(gate.Port, "portale.test", 80));
        // Approved by mistake: a name of the private network, or an address, still leads nowhere.
        Assert.NotEqual(0, await AskAsync(gate.Port, "localhost", 443));
        Assert.NotEqual(0, await AskAsync(gate.Port, "localhost", port));
        Assert.NotEqual(0, await AskAsync(gate.Port, "127.0.0.1", 443));
        Assert.NotEqual(0, await AskAsync(gate.Port, "altro.test", 443));
        Assert.False(await SpeaksWithAnAddressAsync(gate.Port, port));
    }

    [Fact]
    public async Task Gate_Closed_AcceptsNobody()
    {
        var gate = new EgressGate(["portale.test"], Nowhere);
        var port = gate.Port;
        await gate.DisposeAsync();

        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));
    }

    [Theory]
    [InlineData("%PDF-1.7 ...", "pdf")]
    [InlineData("\u00ef\u00bb\u00bf<?xml version=\"1.0\"?><a/>", "xml")]
    [InlineData("mese;arrivi\n1;2", "csv")]
    [InlineData("riga di testo", "txt")]
    [InlineData("PK\u0003\u0004resto", "zip")]
    [InlineData("<!doctype html><p>Accesso scaduto</p>", null)]
    [InlineData("MZ\u0090\u0000\u0003", null)]
    [InlineData("\u007fELF\u0002\u0001\u0001\u0000", null)]
    [InlineData("", null)]
    public void File_IsWhatItsFirstBytesSay(string content, string? kind) => Assert.Equal(kind, FileKind.Of(Encoding.Latin1.GetBytes(content))?.Name);

    [Fact]
    public void Service_DoesNotStartWithoutItsKeyOrWithMadeUpNamesInProduction()
    {
        var good = new BrowserHostOptions { Key = new string('k', 32) };
        var withNames = new BrowserHostOptions { Key = good.Key, LocalHosts = { ["portale.test"] = "127.0.0.1:1" } };

        Assert.Null(good.Problem(production: true));
        Assert.NotNull(new BrowserHostOptions().Problem(production: false));
        Assert.NotNull(new BrowserHostOptions { Key = "corta" }.Problem(production: false));
        Assert.Null(withNames.Problem(production: false));
        Assert.NotNull(withNames.Problem(production: true));
        Assert.True(good.Sandbox);
    }

    /// <summary>The answer of the gate to «connect me to this name»: zero is yes.</summary>
    private static async Task<int> AskAsync(int gate, string host, int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, gate);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        await stream.ReadExactlyAsync(new byte[2]);
        await stream.WriteAsync((byte[])[5, 1, 0, 3, (byte)host.Length, .. Encoding.ASCII.GetBytes(host), (byte)(port >> 8), (byte)port]);
        var answer = new byte[10];
        await stream.ReadExactlyAsync(answer);
        return answer[1];
    }

    private static async Task<bool> SpeaksWithAnAddressAsync(int gate, int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, gate);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        await stream.ReadExactlyAsync(new byte[2]);
        await stream.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(port >> 8), (byte)port });
        var answer = new byte[2];
        var read = await stream.ReadAtLeastAsync(answer, 2, throwOnEndOfStream: false);
        return read == 2 && answer[1] == 0;
    }
}
