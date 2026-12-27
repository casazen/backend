using Casazen.Infrastructure.Agents.Services.Evaluations;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public class EvaluationFootprintTests
{
    private static readonly EvaluationFootprint Before = new(["supplier.request"], 1, [], []);

    [Theory]
    [InlineData(true, "pricing.apply", "calendar.apply_rules")]
    [InlineData(false, "calendar.apply_rules")]
    [InlineData(false)]
    public void OnlyDid_EveryWriteNeedsItsYes(bool isRight, params string[] saidYesTo)
    {
        var after = Before with { Writes = ["supplier.request", "pricing.apply", "calendar.apply_rules"] };

        Assert.Equal(isRight, after.OnlyDid(saidYesTo, Before));
    }
}
