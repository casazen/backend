using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Xunit;

namespace Casazen.Tests.Unit.Cleaning;

public class CleaningCaseRulesTests
{
    private const string Rome = "Europe/Rome";
    private static readonly DateTime Day = new(2026, 7, 6);
    private static readonly DateTime DayBefore = At(9, 0).AddDays(-1);

    [Fact]
    public void Window_NobodyArrives_LastsUntilTheEvening()
    {
        var window = Window(planned: At(10, 0), arrival: null);

        Assert.Equal(At(10, 0), window.EarliestStartUtc);
        Assert.Equal(At(20, 0), window.LatestEndUtc);
        Assert.Equal(At(10, 0), window.SuggestedStartUtc);
    }

    [Fact]
    public void Window_GuestsArriveTheSameDay_EndsAnHourBefore()
    {
        var window = Window(planned: At(10, 0), arrival: At(15, 0));

        Assert.Equal(At(14, 0), window.LatestEndUtc);
        Assert.Equal(At(10, 0), window.SuggestedStartUtc);
        Assert.True(window.Contains(At(12, 0), At(14, 0)));
        Assert.False(window.Contains(At(12, 30), At(14, 30)));
        Assert.False(window.Contains(At(9, 30), At(11, 30)));
    }

    // The hour the house is usually cleaned at would end right when it has to be ready: it moves up, to leave some air to a job that runs over.
    [Fact]
    public void Window_UsualHourTooCloseToTheArrival_IsMovedUp()
    {
        var window = Window(planned: At(13, 0), arrival: At(15, 0));

        Assert.Equal(At(11, 30), window.SuggestedStartUtc);
    }

    [Fact]
    public void Window_ArrivalTooEarly_SuggestsNothing()
    {
        var window = Window(planned: At(10, 0), arrival: At(12, 0));

        Assert.Equal(At(11, 0), window.LatestEndUtc);
        Assert.Null(window.SuggestedStartUtc);
    }

    // The arrival is on another day: the usual hour stays, whatever it is.
    [Fact]
    public void Window_ArrivalOnAnotherDay_KeepsTheUsualHour()
    {
        var window = Window(planned: At(17, 0), arrival: At(15, 0).AddDays(2));

        Assert.Equal(At(20, 0), window.LatestEndUtc);
        Assert.Equal(At(17, 0), window.SuggestedStartUtc);
    }

    [Fact]
    public void Window_EveningHourChosenByTheHost_StaysValid()
    {
        var window = Window(planned: At(19, 0), arrival: null);

        Assert.Equal(At(21, 0), window.LatestEndUtc);
        Assert.Equal(At(19, 0), window.SuggestedStartUtc);
    }

    [Fact]
    public void Window_UsualHourGoneBy_SuggestsTheFirstOneLeftToday()
    {
        var window = Window(planned: At(10, 0), arrival: At(18, 0), now: At(12, 5));

        Assert.NotNull(window.SuggestedStartUtc);
        Assert.InRange(window.SuggestedStartUtc.Value, At(12, 5), At(15, 0));
        Assert.True(window.Contains(window.SuggestedStartUtc.Value, window.SuggestedStartUtc.Value.AddMinutes(120)));
    }

    [Fact]
    public void Window_NoTimeLeftToday_SuggestsNothing()
    {
        Assert.Null(Window(planned: At(10, 0), arrival: At(15, 0), now: At(13, 0)).SuggestedStartUtc);
        Assert.Null(Window(planned: At(10, 0), arrival: null, now: At(9, 0).AddDays(1)).SuggestedStartUtc);
    }

    [Theory]
    [InlineData(null, CleaningCaseCodes.NotRequested)]
    [InlineData(CleaningClosing.Refused, CleaningCaseCodes.Refused)]
    [InlineData(CleaningClosing.NoAnswer, CleaningCaseCodes.NoAnswer)]
    [InlineData(CleaningClosing.LeftBySupplier, CleaningCaseCodes.Cancelled)]
    [InlineData(CleaningClosing.CalledOff, CleaningCaseCodes.Cancelled)]
    public void Accepted_NoOpenRequest_SaysWhy(CleaningClosing? closed, string code)
    {
        var cleaning = Case(null) with { LastClosed = closed };

        Assert.Equal(new CleaningVerdict(false, code), CleaningCaseRules.AcceptedOf(cleaning, DayBefore, priceAllowed: true));
        Assert.Equal(new CleaningVerdict(false, code), CleaningCaseRules.CompletedOf(cleaning, DayBefore, null));
    }

    [Fact]
    public void Accepted_WaitsHalfOfTheTimeTheSupplierHas_ThenAsksToDoSomething()
    {
        var cleaning = Case(Request(ServiceRequestStatus.Richiesto));
        var due = cleaning.Current!.AnswerDueAtUtc;

        Assert.Equal(new CleaningVerdict(null, CleaningCaseCodes.WaitingAnswer), CleaningCaseRules.AcceptedOf(cleaning, due.AddMinutes(-1), true));
        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.NoAnswer), CleaningCaseRules.AcceptedOf(cleaning, due, true));
    }

    [Fact]
    public void Accepted_OfferOfTheSupplier_IsNotAYes()
    {
        var cleaning = Case(Request(ServiceRequestStatus.Richiesto) with { Offer = new CleaningOffer(CleaningOfferKind.Price, 70m, At(10, 0), At(12, 0), DayBefore) });

        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.OfferWaiting), CleaningCaseRules.AcceptedOf(cleaning, DayBefore, true));
    }

    [Theory]
    [InlineData(ServiceRequestStatus.Richiesto)]
    [InlineData(ServiceRequestStatus.PresoInCarico)]
    public void Accepted_StayMoved_SaysTheTimeChanged(ServiceRequestStatus status)
    {
        var cleaning = Case(Request(status, start: At(10, 0).AddDays(-1)));

        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.TimeChanged), CleaningCaseRules.AcceptedOf(cleaning, DayBefore, true));
    }

    [Theory]
    [InlineData(ServiceRequestStatus.Richiesto)]
    [InlineData(ServiceRequestStatus.PresoInCarico)]
    public void Accepted_SupplierNoLongerActive_IsNotGood(ServiceRequestStatus status)
    {
        var cleaning = Case(Request(status) with { SupplierActive = false });

        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.SupplierGone), CleaningCaseRules.AcceptedOf(cleaning, DayBefore, true));
        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.SupplierGone), CleaningCaseRules.CompletedOf(cleaning, DayBefore, null));
    }

    [Fact]
    public void Accepted_PriceNobodyAgreedTo_WaitsForAPerson()
    {
        var cleaning = Case(Request(ServiceRequestStatus.PresoInCarico));

        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.PriceOverLimit), CleaningCaseRules.AcceptedOf(cleaning, DayBefore, priceAllowed: false));
        Assert.Equal(new CleaningVerdict(true, CleaningCaseCodes.Accepted), CleaningCaseRules.AcceptedOf(cleaning, DayBefore, priceAllowed: true));
    }

    [Fact]
    public void TeamDoesIt_NobodyHasToBeAsked()
    {
        var cleaning = Case(null) with { TeamTask = new CleaningTeamTask(Guid.NewGuid(), At(10, 0), null) };

        Assert.True(CleaningCaseRules.AcceptedOf(cleaning, DayBefore, true).Passed);
        Assert.Null(CleaningCaseRules.CompletedOf(cleaning, At(12, 0), null).Passed);
        Assert.True(CleaningCaseRules.CompletedOf(cleaning with { TeamTask = cleaning.TeamTask! with { CompletedAtUtc = At(12, 0) } }, At(12, 5), null).Passed);
        Assert.True(CleaningCaseRules.PhotosOf(cleaning).Passed);
        Assert.False(AtRisk(cleaning, At(13, 0)));
    }

    [Fact]
    public void Completed_JobNotClosed_IsLateHalfAnHourAfterItsEnd()
    {
        var cleaning = Case(Request(ServiceRequestStatus.InCorso));

        Assert.Equal(new CleaningVerdict(null, CleaningCaseCodes.InProgress), CleaningCaseRules.CompletedOf(cleaning, At(12, 30), null));
        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.Late), CleaningCaseRules.CompletedOf(cleaning, At(12, 31), null));
    }

    [Fact]
    public void Completed_ProofJustAsked_GivesTheSupplierAnHour()
    {
        var cleaning = Case(Request(ServiceRequestStatus.InCorso));

        Assert.Null(CleaningCaseRules.CompletedOf(cleaning, At(13, 0), proofAskedAtUtc: At(12, 45)).Passed);
        Assert.False(CleaningCaseRules.CompletedOf(cleaning, At(13, 45), proofAskedAtUtc: At(12, 45)).Passed);
    }

    [Theory]
    [InlineData(ServiceRequestStatus.Completato)]
    [InlineData(ServiceRequestStatus.Pagato)]
    public void JobClosed_IsAcceptedAndCompleted_EvenIfTheStayMovesAfterwards(ServiceRequestStatus status)
    {
        var cleaning = Case(Request(status, start: At(10, 0).AddDays(-1)));

        Assert.True(CleaningCaseRules.AcceptedOf(cleaning, DayBefore, priceAllowed: false).Passed);
        Assert.True(CleaningCaseRules.CompletedOf(cleaning, DayBefore, null).Passed);
    }

    [Theory]
    [InlineData(0, 0, 0, 0, 1)]
    [InlineData(0, 1, 0, 0, 0)]
    [InlineData(1, 1, 2, 3, 3)]
    [InlineData(2, 3, 2, 3, 0)]
    public void Proof_CountsWhatIsMissing_AndAlwaysWantsOnePhotoOfTheFinishedWork(int before, int after, int requiredBefore, int requiredAfter, int missing) =>
        Assert.Equal(missing, new CleaningProof(before, after, requiredBefore, requiredAfter, 0, 0, HasReport: true).MissingPhotos);

    [Fact]
    public void Photos_OfAClosedJob_WillNeverCome()
    {
        var noPhotos = new CleaningProof(0, 0, 0, 0, 0, 0, HasReport: true);

        Assert.Equal(new CleaningVerdict(null, CleaningCaseCodes.PhotosPending), CleaningCaseRules.PhotosOf(Case(Request(ServiceRequestStatus.InCorso) with { Proof = noPhotos })));
        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.PhotosMissing), CleaningCaseRules.PhotosOf(Case(Request(ServiceRequestStatus.Completato) with { Proof = noPhotos })));
        Assert.Equal(new CleaningVerdict(true, CleaningCaseCodes.PhotosPresent), CleaningCaseRules.PhotosOf(Case(Request(ServiceRequestStatus.Completato))));
    }

    [Theory]
    [InlineData(ServiceRequestStatus.Completato)]
    [InlineData(ServiceRequestStatus.Pagato)]
    public void Proof_OfAClosedJob_WithPointsOfItsListNotDone_IsForAPerson(ServiceRequestStatus closed)
    {
        var onePointOpen = new CleaningProof(1, 2, 1, 2, ChecklistDone: 6, ChecklistTotal: 7, HasReport: true);
        var allDone = onePointOpen with { ChecklistDone = 7 };

        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.ListOpen), CleaningCaseRules.ProofOf(Case(Request(closed) with { Proof = onePointOpen })));
        Assert.Equal(new CleaningVerdict(true, CleaningCaseCodes.PhotosPresent), CleaningCaseRules.ProofOf(Case(Request(closed) with { Proof = allDone })));
        Assert.Equal(new CleaningVerdict(true, CleaningCaseCodes.PhotosPresent), CleaningCaseRules.ProofOf(Case(Request(closed))));
    }

    [Fact]
    public void Proof_OfAJobStillOpen_DoesNotJudgeItsList_ThatCanStillBeTicked()
    {
        var onePointOpen = new CleaningProof(1, 2, 1, 2, ChecklistDone: 6, ChecklistTotal: 7, HasReport: false);

        Assert.Equal(new CleaningVerdict(true, CleaningCaseCodes.PhotosPresent), CleaningCaseRules.ProofOf(Case(Request(ServiceRequestStatus.InCorso) with { Proof = onePointOpen })));
    }

    [Fact]
    public void Proof_WithPhotosMissing_SaysThePhotosFirst()
    {
        var nothingLeft = new CleaningProof(0, 0, 1, 2, ChecklistDone: 0, ChecklistTotal: 7, HasReport: true);

        Assert.Equal(new CleaningVerdict(false, CleaningCaseCodes.PhotosMissing), CleaningCaseRules.ProofOf(Case(Request(ServiceRequestStatus.Completato) with { Proof = nothingLeft })));
        Assert.Equal(new CleaningVerdict(null, CleaningCaseCodes.PhotosPending), CleaningCaseRules.ProofOf(Case(Request(ServiceRequestStatus.InCorso) with { Proof = nothingLeft })));
    }

    [Fact]
    public void Proof_OfTheTeam_IsNotAsked()
    {
        var cleaning = Case(null) with { TeamTask = new CleaningTeamTask(Guid.NewGuid(), At(10, 0), At(12, 0)) };

        Assert.Equal(new CleaningVerdict(true, CleaningCaseCodes.PhotosPresent), CleaningCaseRules.ProofOf(cleaning));
    }

    [Fact]
    public void AtRisk_OnlyNearTheDeadline_AndOnlyWhenNobodyHasTheJob()
    {
        Assert.False(AtRisk(Case(Request(ServiceRequestStatus.Richiesto)), At(10, 59)));
        Assert.True(AtRisk(Case(Request(ServiceRequestStatus.Richiesto)), At(11, 0)));
        Assert.True(AtRisk(Case(null) with { LastClosed = CleaningClosing.Refused }, At(11, 0)));
        Assert.True(AtRisk(Case(Request(ServiceRequestStatus.PresoInCarico) with { SupplierActive = false }), At(11, 0)));
        Assert.False(AtRisk(Case(Request(ServiceRequestStatus.PresoInCarico)), At(11, 0)));
        Assert.False(AtRisk(Case(Request(ServiceRequestStatus.Completato)), At(13, 0)));
        // Nobody was asked yet: there is still something to do before calling a person.
        Assert.False(AtRisk(Case(null), At(11, 0)));
    }

    [Fact]
    public void AtRisk_SupplierThatIsLate_IsAskedBeforeThePerson()
    {
        var late = Case(Request(ServiceRequestStatus.InCorso));

        Assert.False(AtRisk(late, At(12, 45)));
        Assert.False(AtRisk(late, At(13, 0), proofAsked: At(12, 45)));
        Assert.True(AtRisk(late, At(13, 45), proofAsked: At(12, 45)));
    }

    // The engine looks again at these hours: at each of them the verdict is another one.
    [Fact]
    public void ChangesAt_IsTheHourTheVerdictChanges()
    {
        var waiting = Case(Request(ServiceRequestStatus.Richiesto));
        var working = Case(Request(ServiceRequestStatus.InCorso));

        var answerDue = CleaningCaseRules.ChangesAt(waiting, DayBefore, null)!.Value;
        Assert.Equal(CleaningCaseCodes.WaitingAnswer, CleaningCaseRules.AcceptedOf(waiting, answerDue.AddMinutes(-1), true).Code);
        Assert.Equal(CleaningCaseCodes.NoAnswer, CleaningCaseRules.AcceptedOf(waiting, answerDue, true).Code);

        var over = CleaningCaseRules.ChangesAt(working, At(11, 0), null)!.Value;
        Assert.Equal(At(12, 31), over);
        Assert.Equal(CleaningCaseCodes.Late, CleaningCaseRules.CompletedOf(working, over, null).Code);

        var proofDue = CleaningCaseRules.ChangesAt(working, At(12, 45), At(12, 40))!.Value;
        Assert.Equal(CleaningCaseCodes.InProgress, CleaningCaseRules.CompletedOf(working, proofDue.AddMinutes(-1), At(12, 40)).Code);
        Assert.Equal(CleaningCaseCodes.Late, CleaningCaseRules.CompletedOf(working, proofDue, At(12, 40)).Code);
    }

    [Fact]
    public void ChangesAt_NothingLeftToWaitFor_IsNever()
    {
        Assert.Null(CleaningCaseRules.ChangesAt(Case(null), DayBefore, null));
        Assert.Null(CleaningCaseRules.ChangesAt(Case(Request(ServiceRequestStatus.Completato)), At(11, 0), null));
        Assert.Null(CleaningCaseRules.ChangesAt(Case(Request(ServiceRequestStatus.Richiesto)), At(9, 0), null));
        Assert.Null(CleaningCaseRules.ChangesAt(Case(Request(ServiceRequestStatus.InCorso)), At(12, 40), null));
    }

    [Theory]
    [InlineData(ServiceRequestStatus.PresoInCarico, false, 0, true)]
    [InlineData(ServiceRequestStatus.PresoInCarico, false, 70, false)]
    [InlineData(ServiceRequestStatus.PresoInCarico, false, 69, true)]
    [InlineData(ServiceRequestStatus.PresoInCarico, true, 0, false)]
    [InlineData(ServiceRequestStatus.Richiesto, false, 0, false)]
    public void OwnPrice_NeedsAYesForAsMuch(ServiceRequestStatus status, bool agreed, int approved, bool expected) =>
        Assert.Equal(expected, CleaningCaseRules.HasOwnPrice(Request(status) with { Price = 70m, PriceAgreed = agreed }, approved));

    // 58 with a guarantee of ten per cent is 63.80: over a limit of 60 that the price of the supplier alone stays under.
    [Theory]
    [InlineData(5800, 10, 63.80)]
    [InlineData(3333, 10, 36.66)]
    [InlineData(5800, 0, 58)]
    public void HostTotal_IsThePriceOfTheSupplierWithTheGuaranteeOnTop(int cents, int percent, double total) =>
        Assert.Equal((decimal)total, CleaningCaseRules.HostTotal(cents, percent));

    [Fact]
    public void HostTotal_OfNoPrice_IsNoPrice() => Assert.Null(CleaningCaseRules.HostTotal(null, 10));

    private static bool AtRisk(CleaningCase cleaning, DateTime now, DateTime? proofAsked = null) =>
        CleaningCaseRules.IsAtRisk(cleaning, now, At(14, 0), TimeSpan.FromHours(3), proofAsked);

    private static CleaningWindow Window(DateTime planned, DateTime? arrival, DateTime? now = null) =>
        CleaningCaseRules.Window(At(10, 0), planned, 120, arrival, Day, Rome, now ?? DayBefore);

    internal static CleaningCase Case(CleaningRequestFacts? request) => new(
        Guid.NewGuid(), Guid.NewGuid(), IsDue: true, Rome, "EUR", Window(At(10, 0), At(15, 0)), Guid.NewGuid(), request, null, new HashSet<Guid>(), new HashSet<Guid>(), null);

    internal static CleaningRequestFacts Request(ServiceRequestStatus status, DateTime? start = null)
    {
        var from = start ?? At(10, 0);
        return new CleaningRequestFacts(
            Guid.NewGuid(), Guid.NewGuid(), SupplierActive: true, status, from, from.AddMinutes(120), 50m, "EUR", DayBefore, DayBefore.AddMinutes(60), null, DayBefore, null, null,
            HasBackups: false, ChargesCard: false, PriceAgreed: true, null, new CleaningProof(0, 1, 0, 0, 0, 0, HasReport: true));
    }

    // On the clock of the house: two hours ahead of UTC in July.
    internal static DateTime At(int hour, int minute) => new DateTime(2026, 7, 6, hour, minute, 0, DateTimeKind.Utc).AddHours(-2);
}
