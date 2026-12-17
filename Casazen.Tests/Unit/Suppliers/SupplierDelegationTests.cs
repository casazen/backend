using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Suppliers.Mapping;
using Xunit;

namespace Casazen.Tests.Unit.Suppliers;

public class SupplierDelegationTests
{
    [Theory]
    [InlineData(" 6f1c2b8e-5a1d-4c55-9a51-2b7c8f0e1d22 ", true)]
    [InlineData("00000000-0000-0000-0000-000000000000", false)]
    [InlineData("not-a-guid", false)]
    [InlineData(null, false)]
    public void TryParseHeader_AcceptsOnlyARealSupplierOrgId(string? value, bool expected)
    {
        Assert.Equal(expected, SupplierDelegation.TryParseHeader(value, out _));
    }

    [Fact]
    public void MergeAgencyOnly_RefusesTheOtherCustomersRequestsInTheOrderAsked()
    {
        var other = Guid.NewGuid();
        var agency = Guid.NewGuid();
        var accepted = new ServiceRequestBatchResult(agency, true, ServiceRequestStatus.PresoInCarico, null, null, []);

        var results = SupplierDelegation.MergeAgencyOnly([other, agency], new HashSet<Guid> { agency }, [accepted]);

        Assert.Collection(results,
            refused =>
            {
                Assert.Equal(other, refused.Id);
                Assert.False(refused.Accepted);
                Assert.Equal(SupplierDelegation.NotAgencyRequestCode, refused.Code);
            },
            result => Assert.Same(accepted, result));
    }

    [Fact]
    public void Redact_HidesWhoTheOtherCustomersAreAndTheSupplierNotes()
    {
        var agency = Guid.NewGuid();
        var other = Guid.NewGuid();
        var calendar = new SupplierCalendarDto
        {
            Requests =
            [
                new SupplierCalendarRequestDto { Id = agency, ClientLabel = "Agenzia", Comune = "Como", ServiceName = "Pulizia" },
                new SupplierCalendarRequestDto { Id = other, ClientLabel = "Mario R.", Comune = "Lecco", ServiceName = "Pulizia" },
            ],
            TimeOff = [new SupplierTimeOffDto { Label = "Visita medica" }],
            Blocks = [new SupplierBlockDto { Label = "Cliente privato" }],
        };

        SupplierDelegatedViews.Redact(calendar, new HashSet<Guid> { agency });

        var mine = calendar.Requests.Single(r => r.Id == agency);
        var theirs = calendar.Requests.Single(r => r.Id == other);
        Assert.Equal(("Agenzia", "Como"), (mine.ClientLabel, mine.Comune));
        Assert.Equal(((string?)null, (string?)null), (theirs.ClientLabel, theirs.Comune));
        Assert.Equal("Pulizia", theirs.ServiceName);
        Assert.Null(calendar.TimeOff.Single().Label);
        Assert.Null(calendar.Blocks.Single().Label);
    }
}
