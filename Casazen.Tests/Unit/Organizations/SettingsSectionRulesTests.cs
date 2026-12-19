using Casazen.Core.Authorization;
using Casazen.Core.Organizations.Services;
using Xunit;

namespace Casazen.Tests.Unit.Organizations;

public class SettingsSectionRulesTests
{
    private static readonly SettingsSectionDefinition Channels =
        SettingsSectionRules.Sections.Single(s => s.Key == SettingsSectionRules.Channels);

    private static readonly string SettingsManage = SettingsCaller.Grant(AccountContext.Key, AccountContext.Permissions.SettingsManage);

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
        Assert.Equal(SettingsSectionState.Hidden, SettingsSectionRules.StateOf(Channels, Caller(false, grant, SettingsManage), []));
        Assert.Equal(SettingsSectionState.Active, SettingsSectionRules.StateOf(Channels, Caller(false, grant, SettingsManage), ["channels"]));
    }

    [Fact]
    public void StateOf_ACollaboratorWithTheReadPermission_SeesNoSection()
    {
        var reader = Caller(false, SettingsCaller.Grant(OrgRoleCatalog.ShortRent, "ota.read"), SettingsCaller.Grant(OrgRoleCatalog.ShortRent, "property.read"));

        Assert.False(reader.IsAgencyAdmin);
        Assert.All(SettingsSectionRules.Sections, section =>
            Assert.Equal(SettingsSectionState.Hidden, SettingsSectionRules.StateOf(section, reader, ["channels", "compliance", "operations", "direct-booking"])));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void IsAgencyAdmin_IsTheBillingAdminOrWhoManagesTheSettings(bool billingAdmin, bool settingsManage, bool expected)
    {
        var caller = settingsManage ? Caller(billingAdmin, SettingsManage) : Caller(billingAdmin);

        Assert.Equal(expected, caller.IsAgencyAdmin);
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
