using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Organizations.Contracts;
using Casazen.Core.Organizations.Services;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Organizations.Services;

public sealed class SettingsSectionService(AppDbContext db, IConfiguration configuration) : ISettingsSectionService
{
    public const string Cin = "cin";
    public const string AlloggiatiCredentials = "alloggiati_credentials";
    public const string Description = "description";

    public async Task<SettingsSectionsView> ListAsync(HostScope? scope, Guid orgId, SettingsCaller caller, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var modules = (await CommercialModuleAccess.ResolveAsync(db, orgId, configuration, ct)).Modules;
        var sections = new List<SettingsSection>();
        foreach (var definition in SettingsSectionRules.Sections)
        {
            var state = SettingsSectionRules.StateOf(definition, caller, modules);
            if (state == SettingsSectionState.Hidden)
                continue;
            var toComplete = state == SettingsSectionState.Active && scope is not null
                ? await ToCompleteAsync(definition.Key, scope, modules, ct)
                : [];
            sections.Add(new SettingsSection(definition.Key, definition.Module, state, toComplete, SettingsSectionRules.CanEdit(definition, caller, state)));
        }

        return new SettingsSectionsView(caller.IsBillingAdmin, sections);
    }

    // Codes only, never which property: the section page lists them with the rules of its own permission.
    private async Task<IReadOnlyList<string>> ToCompleteAsync(string section, HostScope scope, IReadOnlyCollection<string> modules, CancellationToken ct)
    {
        var properties = db.Properties.AsNoTracking().InScope(scope).Where(p => p.RentalMode == RentalMode.Short);
        switch (section)
        {
            case SettingsSectionRules.Compliance:
                var italian = await properties
                    .Select(p => new { p.Country, p.CinCode, Police = db.PropertyQuesturaCredentials.Any(c => c.PropertyId == p.Id) })
                    .ToListAsync(ct);
                var codes = new List<string>();
                if (italian.Any(p => CinFormat.IsRequiredForCountry(p.Country) && CinFormat.GetStatus(p.CinCode) != CinStatus.Valid))
                    codes.Add(Cin);
                if (modules.Contains("compliance") && italian.Any(p => CinFormat.IsRequiredForCountry(p.Country) && !p.Police))
                    codes.Add(AlloggiatiCredentials);
                return codes;
            case SettingsSectionRules.Properties:
                return await properties.AnyAsync(p => p.Description == "", ct) ? [Description] : [];
            default:
                return [];
        }
    }
}
