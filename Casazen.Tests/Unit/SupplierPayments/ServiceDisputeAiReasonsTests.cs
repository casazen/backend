using Casazen.Core.SupplierPayments;
using Xunit;

namespace Casazen.Tests.Unit.SupplierPayments;

public class ServiceDisputeAiReasonsTests
{
    [Fact]
    public void WriteAndRead_KeepBothLanguages()
    {
        var reasons = new ServiceDisputeAiReasons(["Lista completa"], ["Checklist complete"]);

        var read = ServiceDisputeAiReasons.Read(reasons.Write());

        Assert.Equal(["Lista completa"], read.Italian);
        Assert.Equal(["Checklist complete"], read.English);
    }

    [Fact]
    public void Read_TheFirstStoredForm_IsItalianOnly()
    {
        var read = ServiceDisputeAiReasons.Read("[\"Foto mancanti\"]");

        Assert.Equal(["Foto mancanti"], read.Italian);
        Assert.Empty(read.English);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    public void Read_NothingReadable_IsEmpty(string? json)
    {
        var read = ServiceDisputeAiReasons.Read(json);

        Assert.Empty(read.Italian);
        Assert.Empty(read.English);
    }
}
