using Casazen.Core.Authorization;
using Casazen.Core.Services;

namespace Casazen.Core.Organizations.Services;

public enum SettingsSectionState
{
    Active,
    NotIncluded,
    Hidden,
}

public sealed record SettingsSectionDefinition(string Key, string? Module, string Context, string ReadPermission, string EditPermission);

public sealed record SettingsSection(string Key, string? Module, SettingsSectionState State, IReadOnlyList<string> ToComplete, bool CanEdit);

public sealed record SettingsSectionsView(bool IsBillingAdmin, IReadOnlyList<SettingsSection> Sections);

public sealed record SettingsCaller(IReadOnlySet<string> Grants, bool IsBillingAdmin)
{
    public static string Grant(string context, string permission) => context + ":" + permission;

    public bool Holds(string context, string permission) => Grants.Contains(Grant(context, permission));

    // Settings configure the whole agency: only its owner and administrators reach them, as the client's guard of the hub.
    public bool IsAgencyAdmin => IsBillingAdmin || Holds(AccountContext.Key, AccountContext.Permissions.SettingsManage);
}

public static class SettingsSectionRules
{
    public const string Agency = "agency";
    public const string Team = "team";
    public const string Properties = "properties";
    public const string Channels = "channels";
    public const string Pricing = "pricing";
    public const string Guests = "guests";
    public const string Compliance = "compliance";
    public const string Payments = "payments";
    public const string Owners = "owners";
    public const string Operations = "operations";
    public const string Communication = "communication";
    public const string Site = "site";
    public const string Integrations = "integrations";
    public const string Billing = "billing";

    private const string ShortRent = OrgRoleCatalog.ShortRent;

    // A section carries a module only when the whole section is that module: the base settings of pricing, guests and messages
    // stay usable without the add-ons that extend them, which their own pages gate.
    public static IReadOnlyList<SettingsSectionDefinition> Sections { get; } =
    [
        new(Agency, null, AccountContext.Key, AccountContext.Permissions.SettingsManage, AccountContext.Permissions.SettingsManage),
        new(Team, null, AccountContext.Key, AccountContext.Permissions.MembersManage, AccountContext.Permissions.MembersManage),
        new(Properties, null, ShortRent, "property.read", "property.write"),
        new(Channels, CommercialAddon.Channels, ShortRent, "ota.read", "ota.write"),
        new(Pricing, null, ShortRent, "property.read", "property.write"),
        new(Guests, null, ShortRent, "guest.read", "guest.write"),
        new(Compliance, "compliance", ShortRent, "property.read", "property.write"),
        new(Payments, null, ShortRent, "payment.read", "payment.write"),
        new(Owners, null, ShortRent, "property.read", "property.write"),
        new(Operations, "operations", ShortRent, "property.read", HostPermissions.ServiceRequestWrite),
        new(Communication, null, ShortRent, "booking.read", HostPermissions.GuestPortalManage),
        new(Site, "direct-booking", ShortRent, "property.read", "property.write"),
        new(Integrations, null, AccountContext.Key, AccountContext.Permissions.SettingsManage, AccountContext.Permissions.SettingsManage),
        new(Billing, null, AccountContext.Key, AccountContext.Permissions.BillingRead, AccountContext.Permissions.BillingManage),
    ];

    // NotIncluded is an offer to buy: only who can buy sees it; for everyone else the section does not exist.
    public static SettingsSectionState StateOf(SettingsSectionDefinition section, SettingsCaller caller, IReadOnlyCollection<string> modules)
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(modules);
        if (!caller.IsAgencyAdmin)
            return SettingsSectionState.Hidden;
        if (!caller.Holds(section.Context, section.ReadPermission) && !caller.Holds(section.Context, section.EditPermission))
            return SettingsSectionState.Hidden;
        if (section.Module is null || modules.Contains(section.Module))
            return SettingsSectionState.Active;
        return caller.IsBillingAdmin ? SettingsSectionState.NotIncluded : SettingsSectionState.Hidden;
    }

    public static bool CanEdit(SettingsSectionDefinition section, SettingsCaller caller, SettingsSectionState state) =>
        state == SettingsSectionState.Active && caller.Holds(section.Context, section.EditPermission);
}
