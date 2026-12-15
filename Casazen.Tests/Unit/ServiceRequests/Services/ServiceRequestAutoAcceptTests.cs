using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class ServiceRequestAutoAcceptTests
{
    private static async Task<ServiceRequestScenario> RegularHostAsync()
    {
        var scenario = await ServiceRequestScenario.CreateAsync();
        for (var i = 0; i < 3; i++)
            await scenario.SeedAsync(ServiceRequestStatus.Completato, r => r.BookingId = null);
        await scenario.Agenda.ReplaceSettingsAsync(
            scenario.SupplierOrgId, new SupplierSettingsInput(true, true, true, true, SupplierAgendaDefaults.RespondWithinMinutes));
        return scenario;
    }

    [Fact]
    public async Task CreateAsync_RegularHostAskingACatalogService_IsAcceptedAutomatically()
    {
        using var scenario = await RegularHostAsync();

        var request = await scenario.RequestAsync();

        Assert.Equal((ServiceRequestStatus.PresoInCarico, true), (request.Status, request.AutoAccepted));
    }

    [Fact]
    public async Task CreateAsync_RegularHostTypingADurationWithoutAnAgreedPrice_WaitsForTheSupplier()
    {
        using var scenario = await RegularHostAsync();

        var request = await scenario.RequestAsync(ServiceRequestScenario.FridayAt10, withService: false);

        Assert.Equal((ServiceRequestStatus.Richiesto, false), (request.Status, request.AutoAccepted));
    }
}
