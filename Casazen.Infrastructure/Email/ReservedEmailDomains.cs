namespace Casazen.Infrastructure.Email;

// RFC 2606 and RFC 6761 reserve these names: no mail server ever accepts mail for them, so a message to one only bounces and costs the
// reputation of the sending domain.
public static class ReservedEmailDomains
{
    private static readonly string[] NeverDeliveredTopLevel = ["invalid", "localhost", "local", "test", "example"];

    private static readonly string[] NeverDeliveredDomains = ["example.com", "example.org", "example.net"];

    public static bool IsNeverDeliveredDomain(string domain)
    {
        var name = domain.Trim().ToLowerInvariant().TrimEnd('.');
        if (name.Length == 0)
            return true;

        return NeverDeliveredTopLevel.Any(top => name == top || name.EndsWith($".{top}", StringComparison.Ordinal))
            || NeverDeliveredDomains.Any(reserved => name == reserved || name.EndsWith($".{reserved}", StringComparison.Ordinal));
    }

    public static bool IsNeverDeliveredAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return true;

        var at = address.LastIndexOf('@');
        return at < 0 || IsNeverDeliveredDomain(address[(at + 1)..]);
    }
}
