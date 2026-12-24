namespace Casazen.Core.Platform;

/// <summary>
/// Whether what CasaZen sends reaches the outside world: the guests to Alloggiati Web, the replies to the chat of a channel. On the test environment it
/// does not, so nobody can act on what stays unsent and it must not become work to do.
/// </summary>
public sealed record OutsideDelivery(bool Real)
{
    public static OutsideDelivery Default { get; } = new(true);
}
