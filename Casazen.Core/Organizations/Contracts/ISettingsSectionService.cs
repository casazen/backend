using Casazen.Core.Authorization;
using Casazen.Core.Organizations.Services;

namespace Casazen.Core.Organizations.Contracts;

public interface ISettingsSectionService
{
    Task<SettingsSectionsView> ListAsync(HostScope? scope, Guid orgId, SettingsCaller caller, CancellationToken ct = default);
}
