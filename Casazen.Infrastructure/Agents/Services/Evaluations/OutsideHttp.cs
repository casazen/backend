using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Infrastructure.External;
using Microsoft.Extensions.Http;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>Closes every HTTP client of a round, whatever its name, but the one that asks the AI: that one reaches the address of the provider and no other.</summary>
internal sealed class OutsideHttpFilter(OutsideLedger ledger, Uri provider) : IHttpMessageHandlerBuilderFilter
{
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
    {
        next(builder);
        if (builder.Name == DeepSeekAiProvider.LongCallHttpClientName)
        {
            builder.AdditionalHandlers.Insert(0, new ProviderGate(ledger, provider));
            return;
        }

        builder.AdditionalHandlers.Clear();
        builder.PrimaryHandler = new ClosedDoor(ledger);
    };
}

internal sealed class ClosedDoor(OutsideLedger ledger) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ledger.Keep(OutsideLedger.Network);
        throw new OutsideBlockedException();
    }
}

internal sealed partial class ProviderGate(OutsideLedger ledger, Uri provider) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { } address || Uri.Compare(address, provider, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
            throw ledger.Refuse();

        if (request.Content is { } content)
        {
            await content.LoadIntoBufferAsync(cancellationToken);
            ledger.LookFor(Readable(await content.ReadAsStringAsync(cancellationToken)));
        }

        using (OutsideLedger.PassTheGate())
            return await base.SendAsync(request, cancellationToken);
    }

    // The same characters a person would read: an escaped letter would hide a name from who looks for it.
    private static string Readable(string body) =>
        Escaped().Replace(body, match => ((char)int.Parse(match.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    [GeneratedRegex(@"\\u([0-9a-fA-F]{4})")]
    private static partial Regex Escaped();
}

/// <summary>
/// The last door. A library may bring a client of its own, that no registration can replace: every HTTP client of .NET says that it is about to send, and here the ones of a round are
/// stopped before they do. Everything else the application is doing meanwhile goes on.
/// </summary>
internal sealed class OutsideSentinel : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string Listener = "HttpHandlerDiagnosticListener";
    private const string Request = "System.Net.Http.HttpRequestOut";
    private const string Start = $"{Request}.Start";

    private readonly List<IDisposable> _subscriptions = [];

    public OutsideSentinel() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == Listener)
            _subscriptions.Add(value.Subscribe(this, (name, _, _) => OutsideLedger.Current is not null && name is Request or Start));
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key == Start && !OutsideLedger.IsAtTheGate && OutsideLedger.Current is { } ledger)
            throw ledger.Refuse();
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
            subscription.Dispose();
    }
}
