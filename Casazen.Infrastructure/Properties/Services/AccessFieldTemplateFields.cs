using System.Text.RegularExpressions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Properties.Services;

public sealed partial class AccessFieldTemplateFields(
    IPropertyAccessFieldService fields, IFeatureFlags flags, IGuestPortalLinkService? portalLinks = null)
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    public async Task<IReadOnlySet<string>> KnownKeysAsync(Guid orgId, CancellationToken ct = default) =>
        flags.IsEnabled(FeatureFlags.PropertyAccessFields) ? await fields.OrgKeysAsync(orgId, ct) : None;

    // Every key of the org is known, so a template written for another house is refused as missing, not as a typo. A secret never becomes its value:
    // it is the link to the guest area, where the guest reads it once the release rules allow; with preview the link is a stand-in and nothing is issued.
    public async Task<IReadOnlyDictionary<string, string?>?> FieldsAsync(
        Guid orgId, Guid? propertyId, Guid? bookingId, string? language, string body, bool preview, CancellationToken ct = default)
    {
        var known = await KnownKeysAsync(orgId, ct);
        if (known.Count == 0)
            return null;

        var result = known.ToDictionary(k => k, _ => (string?)null, StringComparer.Ordinal);
        if (propertyId is not { } property)
            return result;

        var values = await fields.MessageValuesAsync(orgId, property, language, ct);
        foreach (var (key, value) in values.Values)
            result[key] = value;

        var secretsUsed = values.SecretKeys.Where(key => UsedIn(body, key)).ToList();
        if (secretsUsed.Count == 0)
            return result;

        var link = preview ? null : await PortalLinkAsync(orgId, bookingId, ct);
        foreach (var key in secretsUsed)
            result[key] = preview ? "[" + key + "]" : link;
        return result;
    }

    private async Task<string?> PortalLinkAsync(Guid orgId, Guid? bookingId, CancellationToken ct)
    {
        if (portalLinks is null || bookingId is not { } booking || !flags.IsEnabled(FeatureFlags.GuestPortal))
            return null;
        return await portalLinks.GetOrCreateAsync(orgId, booking, null, ct) is { } made ? portalLinks.BuildUrl(made.Link) : null;
    }

    private static bool UsedIn(string body, string key) =>
        Variable().Matches(body).Any(m => string.Equals(m.Groups["name"].Value.Trim(), key, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\{\{(?<name>[^{}]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();
}
