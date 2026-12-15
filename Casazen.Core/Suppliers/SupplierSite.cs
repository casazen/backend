using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;

namespace Casazen.Core.Suppliers;

public sealed record SupplierSite(bool Enabled, string[] Domains)
{
    public const int DomainLimit = 10;
    private static readonly Regex Domain = new(
        @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static SupplierSite? Create(bool enabled, string[]? domains)
    {
        if (domains is null || domains.Length > DomainLimit) return null;
        var normalized = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in domains)
        {
            var host = value?.Trim().ToLowerInvariant();
            if (host is null || host.Length > 253 || !Domain.IsMatch(host)
                || host.EndsWith(".localhost", StringComparison.Ordinal)
                || host.EndsWith(".local", StringComparison.Ordinal)) return null;
            normalized.Add(host);
        }
        return new(enabled, normalized.Order(StringComparer.Ordinal).ToArray());
    }

    public static SupplierSite Read(Org? org)
    {
        if (SupplierPlans.For(org).Smart && org?.SupplierSiteDomainsJson is { } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<SupplierSite>(json) is { } site && Create(site.Enabled, site.Domains) is { } valid)
                    return valid;
            }
            catch (JsonException) { }
        }
        return new(false, []);
    }

    // Only the exact origin received in the browser's MessageEvent is eligible, never a path, wildcard or subdomain.
    public bool Allows(string? origin) => Domains.Any(host =>
        string.Equals(origin, "https://" + host, StringComparison.OrdinalIgnoreCase));
}

public sealed record SupplierSiteSettings(bool Smart, bool Enabled, string[] Domains)
{
    public static SupplierSiteSettings From(Org org)
    {
        var site = SupplierSite.Read(org);
        return new(SupplierPlans.For(org).Smart, site.Enabled, site.Domains);
    }
}
