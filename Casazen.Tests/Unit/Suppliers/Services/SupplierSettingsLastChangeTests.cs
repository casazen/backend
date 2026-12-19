using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SupplierSettingsLastChangeTests
{
    [Fact]
    public async Task ReplaceSettingsAsync_RecordsWhenAndWhoChangedThem_WithAShortName()
    {
        var scenario = await ServiceRequestScenario.CreateAsync();
        var before = await scenario.Agenda.GetSettingsAsync(scenario.SupplierOrgId);

        var saved = await scenario.Agenda.ReplaceSettingsAsync(
            scenario.SupplierOrgId,
            new SupplierSettingsInput(true, true, false, true, SupplierAgendaDefaults.RespondWithinMinutes) { ActorUserId = ServiceRequestScenario.SupplierUserId });
        var read = await scenario.Agenda.GetSettingsAsync(scenario.SupplierOrgId);

        Assert.Null(before.LastChange);
        Assert.Equal(new SupplierSettingsLastChange(scenario.Clock.GetUtcNow().UtcDateTime, "Mario F."), saved.LastChange);
        Assert.Equal(saved.LastChange, read.LastChange);
    }

    [Fact]
    public async Task ReplaceSettingsAsync_WithoutAnActor_KeepsTheTimeOnly()
    {
        var scenario = await ServiceRequestScenario.CreateAsync();

        var saved = await scenario.Agenda.ReplaceSettingsAsync(
            scenario.SupplierOrgId, new SupplierSettingsInput(true, true, true, true, SupplierAgendaDefaults.RespondWithinMinutes));

        Assert.NotNull(saved.LastChange);
        Assert.Null(saved.LastChange.By);
    }
}
