using Casazen.Core.Exceptions;
using Casazen.Core.Owners.Contracts;
using Xunit;

namespace Casazen.Tests.Unit.Owners.Services;

public class OwnerPaymentsReportRequestTests
{
    private static readonly Guid Owner = Guid.Parse("0f5b3d0a-7c1e-4f0a-8b1f-6f2f0c9d1a11");

    [Fact]
    public void WithoutParts_ItIsTheSheetOfThePaymentsOfTheMonth()
    {
        var request = OwnerPaymentsReportRequest.Of(Owner, "2027-01", null, null, null);

        Assert.Equal((new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31), OwnerReportFormat.Xlsx), (request.From, request.LastDay, request.Format));
        Assert.Equal([OwnerReportPart.Payments], request.Parts);
        Assert.Equal($"/api/agents/reports/owner-payments?from=2027-01&to=2027-01&owner={Owner:D}&parts=payments&format=xlsx", request.ToAddress());
    }

    [Fact]
    public void Parts_AreTakenOnceAndInTheirOrder()
    {
        var request = OwnerPaymentsReportRequest.Of(Owner, "2026-11", "2027-01", ["costs", "payments", "COSTS"], "pdf");

        Assert.Equal([OwnerReportPart.Payments, OwnerReportPart.Costs], request.Parts);
        Assert.Equal([new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 1)], request.Months());
    }

    [Theory]
    [InlineData(null, null, "payments", "xlsx")]
    [InlineData("2027-13", null, "payments", "xlsx")]
    [InlineData("2027-01-05", null, "payments", "xlsx")]
    [InlineData("2027-02", "2027-01", "payments", "xlsx")]
    [InlineData("2026-01", "2027-01", "payments", "xlsx")]
    [InlineData("2027-01", null, "names", "xlsx")]
    [InlineData("2027-01", null, "1", "docx")]
    [InlineData("2027-01", null, "payments", "docx")]
    public void WhatThePageCannotAsk_IsRefused(string? from, string? to, string part, string format) =>
        Assert.Equal(OwnerPaymentsReportRequest.InvalidCode, Assert.Throws<DomainRuleException>(() => OwnerPaymentsReportRequest.Of(Owner, from, to, [part], format)).Code);

    [Theory]
    [InlineData("months")]
    [InlineData("stays")]
    [InlineData("costs")]
    public void WhatBelongsToOneOwner_NeedsTheOwner(string part) =>
        Assert.Throws<DomainRuleException>(() => OwnerPaymentsReportRequest.Of(null, "2027-01", null, [part], null));

    [Fact]
    public void ThePaymentsOfAWholeYear_AreAllowedForEveryOwner() =>
        Assert.Equal(12, OwnerPaymentsReportRequest.Of(null, "2026-02", "2027-01", null, "csv").Months().Count());
}
