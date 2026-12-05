using System.Text.Json.Nodes;
using Casazen.Core.Services;
using Casazen.Tests.Unit.Marketplace;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateReservationRulesClientTests
{
    private static readonly Guid Org = Guid.Parse("7d1c2b3a-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    [Fact]
    public async Task UpdateReservationRules_PatchesTheRulesOfTheProduct_WithTheChildrenSurchargeAndOnlyWhatTheHostDeclared()
    {
        var h = new OctorateConnectionClientHarness();

        using (h.Scope.Use(Org))
        {
            await h.Client.UpdateReservationRulesAsync(
                "432090",
                "970341",
                new OctorateReservationRules { PetsAllowed = false, SmokersAllowed = false, CheckinTimeStart = 15, CheckinTimeEnd = 23, CheckoutTime = 10 },
                CancellationToken.None);
        }

        var request = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("/connect/rest/v1/content/products/432090/970341/reservation", request.Uri.AbsolutePath);
        var body = JsonNode.Parse(request.Body)!.AsObject();
        Assert.Equal(
            ["checkinTimeEnd", "checkinTimeStart", "checkoutTime", "childrenExtraPrice", "petsAllowed", "smokersAllowed"],
            body.Select(member => member.Key).Order(StringComparer.Ordinal));
        Assert.Equal(0, body["childrenExtraPrice"]!.GetValue<int>());
        Assert.Equal((15, 23, 10), (body["checkinTimeStart"]!.GetValue<int>(), body["checkinTimeEnd"]!.GetValue<int>(), body["checkoutTime"]!.GetValue<int>()));
    }
}
