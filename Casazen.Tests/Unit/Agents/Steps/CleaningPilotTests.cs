using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Cleaning;
using Casazen.Infrastructure.Agents.Services.Memory;
using Casazen.Infrastructure.Agents.Services.Steps.Pilots;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Steps;

/// <summary>The cleaning between two stays as the ready flow describes it: the rules choose, and the AI is asked only when somebody added a word of their own.</summary>
public class CleaningPilotTests
{
    private const string Flow = "cleanings-between-stays";
    private const string Organize = "pulizie";
    private const string Status = "cleaning.status";
    private const string Window = "cleaning.find_window";
    private const string Saturday = "2026-12-26T11:00";

    private static readonly Guid Preferred = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");

    [Fact]
    public async Task NobodyAskedYet_ThePreferredSupplierIsAsked_WithoutTheAi()
    {
        var desk = StepDesk.Of(Flow, Organize)
            .Answers(Status, Missing())
            .Answers(Window, Suppliers(Row(Other, free: true, price: 40), Row(Preferred, preferred: true, free: false)))
            .Answers(SupplierRequestTool.Name, new { });

        var result = await desk.RunAsync();

        Assert.Equal(AgentStepProgress.Completed, result.Progress);
        Assert.Equal([Status, Window, SupplierRequestTool.Name], desk.Actions);
        Assert.Equal(Preferred, SupplierOf(desk));
        Assert.Empty(desk.Asked);
    }

    /// <summary>The functions are told when the case was opened by a job of a supplier: in a trial they look at that job as it is, and not at the stay before anybody was asked.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FunctionsOfTheStep_AreToldWhetherTheCaseIsAboutAJobOfASupplier(bool job)
    {
        var ready = StepDesk.Of(Flow, Organize);
        var subject = new AgentSubject(AgentSubjectTypes.Booking, StepDesk.BookingId, StepDesk.PropertyId, StepDesk.BookingId) { ServiceRequestId = job ? Guid.NewGuid() : null };
        var desk = new StepDesk { Flow = ready.Flow, Step = ready.Step, Subject = subject }
            .Answers(Status, Missing())
            .Answers(Window, Suppliers(Row(Preferred, preferred: true, free: true)))
            .Answers(SupplierRequestTool.Name, new { });

        await desk.RunAsync();

        Assert.NotEmpty(desk.Calls);
        Assert.All(desk.Calls, call => Assert.Equal(job, call.OfAJob));
    }

    [Fact]
    public async Task TheUsualDayOff_LeavesTheJobToSomebodyElse()
    {
        var desk = StepDesk.Of(Flow, Organize)
            .Answers(Status, Missing())
            .Answers(Window, Suppliers(Row(Preferred, preferred: true, free: true), Row(Other, free: true)))
            .Answers(SupplierRequestTool.Name, new { });
        desk.Memories.Add(new AgentRecalledMemory(
            Guid.NewGuid(), AgentMemoryScope.Supplier, null, Preferred,
            new AgentMemoryValue { Code = AgentMemoryCodes.SupplierDayOff, Facts = new Dictionary<string, string> { [AgentHabitObserver.DayFact] = AgentMemoryVocabulary.DayTopic(DayOfWeek.Saturday) } },
            AgentMemoryTrust.Confirmed, Contradicted: false));

        await desk.RunAsync();

        Assert.Equal(Other, SupplierOf(desk));
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task ASupplierThatRefused_IsNeverAskedAgain_AndWithNobodyLeftThePersonIsAsked()
    {
        var desk = StepDesk.Of(Flow, Organize)
            .Answers(Status, Missing())
            .Answers(Window, Suppliers(Row(Preferred, preferred: true, free: true, refused: true), Row(Other, free: true, askedBefore: true)));

        var result = await desk.RunAsync();

        Assert.Equal((AgentStepProgress.Suspended, AgentReasons.AiAsksPerson), (result.Progress, result.ReasonCode));
        Assert.Equal(AgentPilotTexts("CleaningNobodyLeft"), result.Wait!.Question!.Detail);
        Assert.Empty(desk.Asked);
    }

    // cleaning.find_window shows the first suppliers of the screen and says how many follow them: the usual one is always among the first, and nobody left out comes before it.
    [Fact]
    public async Task AListThatWasCut_StillAsksTheUsualSupplier_WithoutTheAi()
    {
        var desk = StepDesk.Of(Flow, Organize)
            .Answers(Status, Missing())
            .Answers(Window, Cut(4, Row(Preferred, preferred: true), Row(Other, free: true)))
            .Answers(SupplierRequestTool.Name, new { });

        await desk.RunAsync();

        Assert.Equal(Preferred, SupplierOf(desk));
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task AListThatWasCut_WithAFirstNobodyCouldBeat_IsChosenFromWithoutTheAi()
    {
        var desk = StepDesk.Of(Flow, Organize)
            .Answers(Status, Missing())
            .Answers(Window, Cut(4, Row(Preferred, preferred: true, askedBefore: true), Row(Other, free: true)))
            .Answers(SupplierRequestTool.Name, new { });

        await desk.RunAsync();

        Assert.Equal(Other, SupplierOf(desk));
        Assert.Empty(desk.Asked);
    }

    // One of those left out may be free where the first of the list is not: the rules cannot say who comes first.
    [Fact]
    public async Task AListThatWasCut_WhoseFirstCouldBeBeaten_IsForTheAi()
    {
        var desk = StepDesk.Of(Flow, Organize)
            .Answers(Status, Missing())
            .Answers(Window, Cut(4, Row(Preferred, preferred: true, askedBefore: true), Row(Other, free: false)))
            .AiEnds("needsPerson", "Chi chiamo?");

        var result = await desk.RunAsync();

        Assert.Equal(AgentStepProgress.Suspended, result.Progress);
        Assert.Single(desk.Asked);
        Assert.DoesNotContain(SupplierRequestTool.Name, desk.Actions);
    }

    [Fact]
    public async Task NoAnswer_IsRemindedOnce_ThenSomebodyElseIsAsked()
    {
        var desk = Called(StepDesk.Of(Flow, Organize), CleaningCaseCodes.NoAnswer)
            .Answers(Status, Open(CleaningCaseCodes.NoAnswer, canRemind: true))
            .Answers(SupplierRemindTool.Name, new { });
        Assert.Equal(AgentStepProgress.Completed, (await desk.RunAsync()).Progress);
        Assert.Equal([Status, SupplierRemindTool.Name], desk.Actions);

        var again = Called(StepDesk.Of(Flow, Organize), CleaningCaseCodes.NoAnswer)
            .Answers(Status, Open(CleaningCaseCodes.NoAnswer, canRemind: true, remindedAt: "2026-12-25T09:00"))
            .Answers(Window, Suppliers(Row(Other, free: true)))
            .Answers(SupplierReplaceTool.Name, new { });
        Assert.Equal(AgentStepProgress.Completed, (await again.RunAsync()).Progress);
        Assert.Equal([Status, Window, SupplierReplaceTool.Name], again.Actions);
        Assert.Empty(again.Asked);
    }

    // A flow that has no question of its own for what a closed job left undone still never counts it as done: its agent asks in its own words.
    [Theory]
    [InlineData(CleaningCaseCodes.PhotosMissing, "CleaningPhotosMissing")]
    [InlineData(CleaningCaseCodes.ListOpen, "CleaningListOpen")]
    public async Task AJobClosedWithoutItsPhotos_OrWithItsListNotComplete_IsForThePerson(string left, string words)
    {
        var desk = Called(StepDesk.Of(Flow, Organize), left).Answers(Status, new
        {
            teamDoesIt = false,
            request = new { canRemind = false },
            accepted = new { ok = true, code = CleaningCaseCodes.Accepted },
            completed = new { ok = true, code = CleaningCaseCodes.Completed },
            photos = new { ok = false, code = left },
        });

        var result = await desk.RunAsync();

        Assert.Equal((AgentStepProgress.Suspended, AgentReasons.AiAsksPerson), (result.Progress, result.ReasonCode));
        Assert.Equal(AgentPilotTexts(words), result.Wait!.Question!.Detail);
        Assert.Equal([Status], desk.Actions);
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task APrice_IsAcceptedExactlyAsItWasOffered_AndTheLimitStaysWithCasaZen()
    {
        var desk = Called(StepDesk.Of(Flow, Organize), CleaningCaseCodes.OfferWaiting)
            .Answers(Status, new { teamDoesIt = false, request = new { offer = new { kind = "price", amount = 75.5m, fitsWindow = true } }, accepted = new { ok = false, code = CleaningCaseCodes.OfferWaiting } })
            .Answers(SupplierAcceptOfferTool.Name, new { });

        await desk.RunAsync();

        Assert.Equal((SupplierAcceptOfferTool.Name, 75.5m), (desk.Done[^1].Tool, desk.Done[^1].Input.GetProperty("amount").GetDecimal()));
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task AnotherTime_ThatDoesNotFit_IsNotAccepted()
    {
        var desk = Called(StepDesk.Of(Flow, Organize), CleaningCaseCodes.OfferWaiting)
            .Answers(Status, new { teamDoesIt = false, request = new { offer = new { kind = "time", fitsWindow = false } }, accepted = new { ok = false, code = CleaningCaseCodes.OfferWaiting } })
            .Answers(Window, Suppliers(Row(Other, free: true)))
            .Answers(SupplierReplaceTool.Name, new { });

        await desk.RunAsync();

        Assert.DoesNotContain(SupplierAcceptOfferTool.Name, desk.Actions);
        Assert.Equal(Other, SupplierOf(desk));
    }

    [Theory]
    [InlineData("Metti sempre un biglietto di benvenuto.")]
    [InlineData("Chiama prima Lucia.")]
    public async Task ATaskAPersonWrote_IsForTheAi_ThatFindsTheReadingsDone(string task)
    {
        var desk = StepDesk.Of(Flow, Organize, task)
            .Answers(Status, Missing())
            .Answers(Window, Suppliers(Row(Preferred, free: true)))
            .Answers(SupplierRequestTool.Name, new { })
            .AiCalls(SupplierRequestTool.Name, new { bookingId = StepDesk.BookingId, supplierId = Preferred, closing = "Ho chiesto la pulizia." });

        var result = await desk.RunAsync();

        Assert.Equal(AgentStepProgress.Completed, result.Progress);
        Assert.Equal([Status, Window, SupplierRequestTool.Name], desk.Actions);
        Assert.Equal(2, Assert.Single(desk.Asked).Messages.Count(message => message.Role == AgentModelRole.Tool));
        Assert.False(desk.Done[^1].Input.TryGetProperty("closing", out _));
        Assert.Equal("Ho chiesto la pulizia.", result.Output!.Value.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task ARuleAPersonAdded_IsForTheAi()
    {
        var desk = StepDesk.Of(Flow, Organize).Answers(Status, Missing()).Answers(Window, Suppliers(Row(Preferred, free: true))).AiEnds("needsPerson", "Chi chiamo?");
        desk.Memories.Add(new AgentRecalledMemory(
            Guid.NewGuid(), AgentMemoryScope.Organization, null, null, new AgentMemoryValue { Text = "Nei fine settimana decido io chi pulisce." }, AgentMemoryTrust.Confirmed, Contradicted: false));

        var result = await desk.RunAsync();

        Assert.Equal(AgentStepProgress.Suspended, result.Progress);
        Assert.Contains("Nei fine settimana decido io", Assert.Single(desk.Asked).Messages[0].Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("it")]
    [InlineData("en")]
    public async Task TheGuest_IsToldOnce(string language)
    {
        var desk = StepDesk.Of(Flow, "ospite", language: language).Answers(GuestHouseNoticeTool.Name, new { });

        var result = await desk.RunAsync();

        Assert.Equal(AgentStepProgress.Completed, result.Progress);
        Assert.Equal([GuestHouseNoticeTool.Name], desk.Actions);
        Assert.Empty(desk.Asked);
    }

    private static string AgentPilotTexts(string key) => Casazen.Infrastructure.Agents.AgentPilotTexts.Get(key, "it");

    private static StepDesk Called(StepDesk desk, string why)
    {
        desk.Memory.Note = why;
        return desk;
    }

    private static object Missing() => new { teamDoesIt = false, accepted = new { ok = false, code = CleaningCaseCodes.NotRequested } };

    private static object Open(string code, bool canRemind, string? remindedAt = null) => new { teamDoesIt = false, request = new { canRemind, remindedAt }, accepted = new { ok = false, code } };

    private static object Suppliers(params object[] rows) => new { window = new { suggestedStart = Saturday }, suppliers = rows };

    private static object Cut(int leftOut, params object[] rows) => new { window = new { suggestedStart = Saturday }, suppliers = rows, suppliersLeftOut = leftOut };

    private static object Row(Guid id, bool preferred = false, bool free = false, decimal? price = null, bool refused = false, bool askedBefore = false) =>
        new { supplierId = id, preferred, free, price, chargesCard = false, refused, askedBefore };

    private static Guid SupplierOf(StepDesk desk) => desk.Done[^1].Input.GetProperty("supplierId").GetGuid();
}
