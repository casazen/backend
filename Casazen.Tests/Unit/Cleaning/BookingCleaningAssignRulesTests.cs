using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Web.Cleaning.DTOs;
using Xunit;

namespace Casazen.Tests.Unit.Cleaning;

public class BookingCleaningAssignRulesTests
{
    private static readonly Guid Supplier = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    private static BookingCleaningCurrent Request(ServiceRequestStatus status, DateTime createdAt, Guid? supplier = null) =>
        new(Guid.NewGuid(), supplier ?? Supplier, status, createdAt);

    [Fact]
    public void Decide_WithoutACleaning_Creates()
    {
        var decision = BookingCleaningAssignRules.Decide(null, Supplier, reassignEnabled: false);

        Assert.Equal(BookingCleaningAssignStep.Create, decision.Step);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decide_SameSupplier_IsUnchanged(bool reassignEnabled)
    {
        var decision = BookingCleaningAssignRules.Decide(Request(ServiceRequestStatus.PresoInCarico, Now), Supplier, reassignEnabled);

        Assert.Equal(BookingCleaningAssignStep.Unchanged, decision.Step);
        Assert.Null(decision.Code);
    }

    [Fact]
    public void Decide_AnotherSupplier_ReassignsOnlyWhenAllowed()
    {
        var current = Request(ServiceRequestStatus.Richiesto, Now);
        var other = Guid.NewGuid();

        Assert.Equal(BookingCleaningAssignStep.Reassign, BookingCleaningAssignRules.Decide(current, other, reassignEnabled: true).Step);
        var refused = BookingCleaningAssignRules.Decide(current, other, reassignEnabled: false);
        Assert.Equal(BookingCleaningAssignStep.Refuse, refused.Step);
        Assert.Equal(BookingCleaningAssignRules.AlreadyAssigned, refused.Code);
    }

    [Fact]
    public void CurrentOf_SkipsRefusedAndCancelled_AndTakesTheLatest()
    {
        var older = Request(ServiceRequestStatus.Richiesto, Now.AddHours(-2));
        var latest = Request(ServiceRequestStatus.PresoInCarico, Now.AddHours(-1));
        var refused = Request(ServiceRequestStatus.Rifiutato, Now);
        var cancelled = Request(ServiceRequestStatus.Annullato, Now.AddMinutes(1));

        Assert.Equal(latest, BookingCleaningAssignRules.CurrentOf([older, refused, latest, cancelled]));
        Assert.Null(BookingCleaningAssignRules.CurrentOf([refused, cancelled]));
    }

    [Theory]
    [InlineData(ServiceRequestStatus.Completato, true)]
    [InlineData(ServiceRequestStatus.Pagato, true)]
    [InlineData(ServiceRequestStatus.Rifiutato, false)]
    [InlineData(ServiceRequestStatus.Annullato, false)]
    public void Covers_OnlyARequestStillStanding(ServiceRequestStatus status, bool expected) =>
        Assert.Equal(expected, BookingCleaningAssignRules.Covers(status));

    [Theory]
    [InlineData(BookingCleaningAssignOutcome.Created, "created")]
    [InlineData(BookingCleaningAssignOutcome.Unchanged, "unchanged")]
    [InlineData(BookingCleaningAssignOutcome.Reassigned, "reassigned")]
    public void AssignmentDto_NamesTheOutcome(BookingCleaningAssignOutcome outcome, string expected)
    {
        var dto = BookingCleaningAssignmentDto.From(
            new BookingCleaningAssignment(outcome, new BookingCleaningState(Guid.NewGuid(), ServiceRequestStatus.Richiesto, Supplier, "Pulizie TEST")));

        Assert.Equal(expected, dto.Outcome);
        Assert.Equal("Richiesto", dto.Cleaning.Status);
    }
}
