using Casazen.Core.Organizations.Services;

namespace Casazen.Web.Organizations.DTOs;

public sealed record SettingsSectionDto(string Key, string? Module, SettingsSectionState State, IReadOnlyList<string> ToComplete, bool CanEdit);

public sealed record SettingsSectionsDto(bool IsBillingAdmin, IReadOnlyList<SettingsSectionDto> Sections)
{
    public static SettingsSectionsDto From(SettingsSectionsView view) => new(
        view.IsBillingAdmin,
        [.. view.Sections.Select(s => new SettingsSectionDto(s.Key, s.Module, s.State, s.ToComplete, s.CanEdit))]);
}
