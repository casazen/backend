using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.ServiceRequests;

public class ServiceRequestPastTests
{
    private static readonly DateTime Created = new(2026, 7, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Taken = Created.AddHours(1);
    private static readonly DateTime Started = Created.AddHours(2);
    private static readonly DateTime Completed = Created.AddHours(3);
    private static readonly DateTime Paid = Created.AddHours(4);
    private static readonly DateTime Today = Created.AddDays(20);

    private static readonly Guid First = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();

    [Theory]
    [InlineData(0, ServiceRequestStatus.Richiesto)]
    [InlineData(59, ServiceRequestStatus.Richiesto)]
    [InlineData(60, ServiceRequestStatus.PresoInCarico)]
    [InlineData(120, ServiceRequestStatus.InCorso)]
    [InlineData(179, ServiceRequestStatus.InCorso)]
    [InlineData(180, ServiceRequestStatus.Completato)]
    [InlineData(240, ServiceRequestStatus.Pagato)]
    public void At_AJobThatWasPaid_GoesBackThroughEachOfItsStates(int minutes, ServiceRequestStatus expected) =>
        Assert.Equal(expected, At(PaidJob(), Created.AddMinutes(minutes)).Status);

    [Fact]
    public void At_BeforeItWasCreated_IsNothing() => Assert.Null(ServiceRequestPast.At(PaidJob(), Created.AddTicks(-1)));

    [Fact]
    public void At_AfterEverything_IsTheRequestAsItIs()
    {
        var job = PaidJob();

        var past = At(job, Today);

        Assert.Equal(
            (job.Status, job.TakenAt, job.StartedAt, job.CompletedAt, job.PaidAt, job.FinalAmountCents, job.QuotedAmountCents, job.CompletionNotes),
            (past.Status, past.TakenAt, past.StartedAt, past.CompletedAt, past.PaidAt, past.FinalAmountCents, past.QuotedAmountCents, past.CompletionNotes));
        Assert.Equal((2, 0), (ServiceRequestJson.ReadPhotos(past.WorkPhotosJson).Count, WorkChecklist.OpenCount(ServiceRequestJson.ReadChecklist(past.ChecklistJson))));
    }

    [Fact]
    public void At_WhileTheJobWasUnderWay_LeavesOutWhatCameLater()
    {
        var past = At(PaidJob(), Started.AddMinutes(30));

        Assert.Equal((Taken, Started, null, null), (past.TakenAt, past.StartedAt, past.CompletedAt, past.PaidAt));
        Assert.Equal((null, null, false, 7000), (past.FinalAmountCents, past.CompletionNotes, past.FinalAmountNeedsConfirmation, past.QuotedAmountCents));
        Assert.Equal("before.jpg", Assert.Single(ServiceRequestJson.ReadPhotos(past.WorkPhotosJson)).Key);
        Assert.Equal((2, 1), (ServiceRequestJson.ReadChecklist(past.ChecklistJson).Count, WorkChecklist.OpenCount(ServiceRequestJson.ReadChecklist(past.ChecklistJson))));
    }

    [Fact]
    public void At_LeavesTheRequestItReadsUntouched()
    {
        var job = PaidJob();

        At(job, Created);

        Assert.Equal((ServiceRequestStatus.Pagato, Paid, 9000), (job.Status, job.PaidAt, job.FinalAmountCents));
        Assert.Equal(2, ServiceRequestJson.ReadPhotos(job.WorkPhotosJson).Count);
    }

    [Fact]
    public void At_BeforeTheSupplierTookTheJob_HasNoPriceOfTheSupplier() => Assert.Null(At(PaidJob(), Created).QuotedAmountCents);

    [Theory]
    [InlineData(-1, ServiceRequestStatus.PresoInCarico, null)]
    [InlineData(0, ServiceRequestStatus.Annullato, ServiceRequestActorParty.Supplier)]
    public void At_AroundACancellation_IsWhatItWas(int minutes, ServiceRequestStatus expected, ServiceRequestActorParty? by)
    {
        var job = Request(ServiceRequestStatus.Annullato);
        (job.TakenAt, job.CancelledAt, job.CancelledBy) = (Taken, Started, ServiceRequestActorParty.Supplier);

        var past = At(job, Started.AddMinutes(minutes));

        Assert.Equal((expected, by, by is null), (past.Status, past.CancelledBy, past.CancelledAt is null));
    }

    [Fact]
    public void At_ARequestThatExpired_WaitsUntilItDoes()
    {
        var job = Request(ServiceRequestStatus.Annullato);
        (job.CancelledAt, job.CancelledBy) = (Started, ServiceRequestActorParty.System);

        Assert.Equal((ServiceRequestStatus.Richiesto, ServiceRequestStatus.Annullato), (At(job, Taken).Status, At(job, Started).Status));
    }

    // The refusal has no hour of its own.
    [Fact]
    public void At_ARefusal_CountsFromTheLastChange()
    {
        var job = Request(ServiceRequestStatus.Rifiutato);
        (job.UpdatedAt, job.RejectionReason) = (Started, "Sono via (TEST)");

        var (before, after) = (At(job, Taken), At(job, Started));

        Assert.Equal((ServiceRequestStatus.Richiesto, null), (before.Status, before.RejectionReason));
        Assert.Equal((ServiceRequestStatus.Rifiutato, "Sono via (TEST)"), (after.Status, after.RejectionReason));
    }

    [Theory]
    [InlineData(ServiceRequestStatus.PresoInCarico, ServiceRequestStatus.Richiesto)]
    [InlineData(ServiceRequestStatus.InCorso, ServiceRequestStatus.PresoInCarico)]
    [InlineData(ServiceRequestStatus.Completato, ServiceRequestStatus.PresoInCarico)]
    [InlineData(ServiceRequestStatus.Pagato, ServiceRequestStatus.PresoInCarico)]
    public void At_AStateWithoutItsHour_CountsFromTheLastChange(ServiceRequestStatus status, ServiceRequestStatus before)
    {
        var job = Request(status);
        job.UpdatedAt = Started;

        Assert.Equal((before, status), (At(job, Taken).Status, At(job, Started).Status));
    }

    [Fact]
    public void At_BeforeItWasGivenToAnotherSupplier_IsOfTheFirstOne()
    {
        var job = Request(ServiceRequestStatus.Richiesto);
        (job.SupplierOrgId, job.PreviousSupplierOrgId, job.ReassignedAt) = (Second, First, Started);

        var (before, after) = (At(job, Taken), At(job, Started));

        Assert.Equal((First, null, null), (before.SupplierOrgId, before.PreviousSupplierOrgId, before.ReassignedAt));
        Assert.Equal((Second, (Guid?)First), (after.SupplierOrgId, after.PreviousSupplierOrgId));
    }

    [Fact]
    public void At_BeforeTheBackupTookTheJob_TheHostSeesThePrimary()
    {
        var group = new ServiceRequestGroup { ClosedAt = Started };
        var primary = Request(ServiceRequestStatus.Annullato);
        (primary.Group, primary.GroupRole, primary.CancelledAt, primary.CancelledBy) = (group, ServiceRequestGroupRole.ReplacedPrimary, Started, ServiceRequestActorParty.System);
        var backup = Request(ServiceRequestStatus.PresoInCarico);
        (backup.Group, backup.GroupRole, backup.TakenAt) = (group, ServiceRequestGroupRole.PromotedBackup, Started);

        Assert.Equal((true, ServiceRequestStatus.Richiesto, false), Seen(Taken));
        Assert.Equal((false, ServiceRequestStatus.Annullato, true), Seen(Started));

        (bool, ServiceRequestStatus, bool) Seen(DateTime moment) =>
            (ServiceRequestGroupRules.IsVisibleToHost(At(primary, moment).GroupRole), At(primary, moment).Status, ServiceRequestGroupRules.IsVisibleToHost(At(backup, moment).GroupRole));
    }

    [Fact]
    public void At_WhileAQuoteWasWaiting_ShowsItAgain()
    {
        var job = Request(ServiceRequestStatus.PresoInCarico);
        (job.TakenAt, job.QuotedAmountCents) = (Started, 8000);
        job.QuoteEventsJson = ServiceRequestJson.Serialize<ServiceRequestQuoteEvent>(
            [new(ServiceRequestQuoteEventKinds.Sent, Taken, 8000), new(ServiceRequestQuoteEventKinds.Accepted, Started, 8000)]);

        Assert.Null(ServiceRequestQuoteRules.PendingOf(At(job, Created)));
        Assert.Equal((Taken, 8000), ServiceRequestQuoteRules.PendingOf(At(job, Taken)) is { } quote ? (quote.SentAt, quote.TotalCents) : default);
        Assert.Null(ServiceRequestQuoteRules.PendingOf(At(job, Started)));
        Assert.Single(ServiceRequestJson.ReadQuoteEvents(At(job, Taken).QuoteEventsJson));
    }

    [Fact]
    public void At_AfterItWasGivenToAnotherSupplier_HasNoQuoteOfTheFirst()
    {
        var job = Request(ServiceRequestStatus.Richiesto);
        (job.SupplierOrgId, job.PreviousSupplierOrgId, job.ReassignedAt) = (Second, First, Started);
        job.QuoteEventsJson = ServiceRequestJson.Serialize<ServiceRequestQuoteEvent>([new(ServiceRequestQuoteEventKinds.Sent, Taken, 8000)]);

        Assert.NotNull(ServiceRequestQuoteRules.PendingOf(At(job, Taken)));
        Assert.Null(ServiceRequestQuoteRules.PendingOf(At(job, Completed)));
    }

    [Fact]
    public void At_BeforeAnOfferThatStillWaits_HasNone()
    {
        var quoted = Request(ServiceRequestStatus.Richiesto);
        (quoted.QuoteSentAt, quoted.QuoteTotalCents, quoted.QuoteScheduledStartUtc) = (Started, 8000, Paid);
        var moved = Request(ServiceRequestStatus.Richiesto);
        (moved.ProposedAt, moved.ProposedStartUtc, moved.ProposedEndUtc) = (Started, Paid, Paid.AddHours(2));

        Assert.Null(At(quoted, Taken).QuoteSentAt);
        Assert.Equal((Started, Paid), (At(quoted, Started).QuoteSentAt, At(quoted, Started).QuoteScheduledStartUtc));
        Assert.Null(At(moved, Taken).ProposedStartUtc);
        Assert.Equal(Paid, At(moved, Started).ProposedStartUtc);
    }

    [Fact]
    public void At_BeforeTheReminder_WasNotRemindedYet()
    {
        var job = Request(ServiceRequestStatus.Richiesto);
        job.LastRemindedAt = Started;

        Assert.Equal((null, Started), (At(job, Taken).LastRemindedAt, At(job, Started).LastRemindedAt));
    }

    private static ServiceRequest At(ServiceRequest request, DateTime moment) => ServiceRequestPast.At(request, moment) ?? throw new InvalidOperationException("The request did not exist yet.");

    private static ServiceRequest Request(ServiceRequestStatus status) => new() { SupplierOrgId = First, Category = ServiceCategories.Cleaning, Status = status, CreatedAt = Created, UpdatedAt = Today };

    private static ServiceRequest PaidJob()
    {
        var job = Request(ServiceRequestStatus.Pagato);
        (job.TakenAt, job.StartedAt, job.CompletedAt, job.PaidAt) = (Taken, Started, Completed, Paid);
        (job.QuotedAmountCents, job.FinalAmountCents, job.CompletionNotes) = (7000, 9000, "Fatto (TEST)");
        job.WorkPhotosJson = ServiceRequestJson.Serialize<ServiceRequestPhoto>(
            [new(Guid.NewGuid(), "before.jpg", Started, WorkPhotoPhase.Before), new(Guid.NewGuid(), "after.jpg", Completed, WorkPhotoPhase.After)]);
        job.ChecklistJson = ServiceRequestJson.Serialize<WorkChecklistEntry>([new("beds", Started.AddMinutes(10)), new("floors", Completed)]);
        return job;
    }
}
