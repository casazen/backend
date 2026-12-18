using Casazen.Core.Authorization;
using Casazen.Core.Organizations.Services;
using Xunit;

namespace Casazen.Tests.Unit.Organizations;

public class SettingsSectionRulesTests
{
    private static readonly SettingsSectionDefinition Channels =
        SettingsSectionRules.Sections.Single(s => s.Key == SettingsSectionRules.Channels);

    private static SettingsCaller Caller(bool billingAdmin, params string[] grants) =>
        new(grants.ToHashSet(StringComparer.Ordinal), billingAdmin);

    [Fact]
    public void Sections_HaveUniqueKeys_AndNoneIsOfTheLongRentContext()
    {
        Assert.Equal(SettingsSectionRules.Sections.Count, SettingsSectionRules.Sections.Select(s => s.Key).Distinct().Count());
        Assert.DoesNotContain(SettingsSectionRules.Sections, s => s.Context == OrgRoleCatalog.LongRent);
    }

    [Fact]
    public void StateOf_WithoutThePermission_IsHidden()
    {
        Assert.Equal(SettingsSectionState.Hidden, SettingsSectionRules.StateOf(Channels, Caller(true), ["channels"]));
    }

    [Fact]
    public void StateOf_AModuleNotInThePlan_IsOfferedOnlyToTheBillingAdmin()
    {
        var grant = SettingsCaller.Grant(OrgRoleCatalog.ShortRent, "ota.read");

        Assert.Equal(SettingsSectionState.NotIncluded, SettingsSectionRules.StateOf(Channels, Caller(true, grant), []));
        Assert.Equal(SettingsSectionState.Hidden, SettingsSectionRules.StateOf(Channels, Caller(false, grant), []));
        Assert.Equal(SettingsSectionState.Active, SettingsSectionRules.StateOf(Channels, Caller(false, grant), ["channels"]));
    }

    [Fact]
    public void CanEdit_NeedsTheEditPermission_AndAnActiveSection()
    {
        var reader = Caller(false, SettingsCaller.Grant(OrgRoleCatalog.ShortRent, "ota.read"));
        var writer = Caller(true, SettingsCaller.Grant(OrgRoleCatalog.ShortRent, "ota.write"));

        Assert.False(SettingsSectionRules.CanEdit(Channels, reader, SettingsSectionState.Active));
        Assert.True(SettingsSectionRules.CanEdit(Channels, writer, SettingsSectionState.Active));
        Assert.False(SettingsSectionRules.CanEdit(Channels, writer, SettingsSectionState.NotIncluded));
    }
}
