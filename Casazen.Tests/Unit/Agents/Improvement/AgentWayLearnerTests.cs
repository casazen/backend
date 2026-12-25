using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Improvement;

public class AgentWayLearnerTests
{
    private static readonly DateTime Start = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid House = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Supplier = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public void Learn_SameActionsWithInputsFromTheCase_WritesTheWholeWay()
    {
        var learned = Learn(Cases(8));

        Assert.NotNull(learned);
        Assert.True(learned.Way.Ends);
        Assert.Equal(["job.status", "job.request"], learned.Way.Moves.Select(move => move.Tool));
        Assert.All(learned.Recognized, Assert.True);
        Assert.Contains("$from", learned.Way.Moves[1].Input.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void Next_CaseLikeTheOthers_DoesTheActionsWithItsOwnValuesAndEnds()
    {
        var way = Learn(Cases(8))!.Way;
        var work = Case(20);

        var first = AgentWayFollower.Next(way, work with { Turns = [] });
        var second = AgentWayFollower.Next(way, work with { Turns = [work.Turns[0]] });
        var last = AgentWayFollower.Next(way, work);

        Assert.Equal("job.status", first!.Tool);
        Assert.Equal("job.request", second!.Tool);
        Assert.Equal(work.Subject.Id, second.Input!.Value.GetProperty("bookingId").GetGuid());
        Assert.Equal("2026-11-23", second.Input!.Value.GetProperty("day").GetString());
        Assert.Null(last!.Tool);
    }

    [Fact]
    public void Learn_FewCasesOrFewDays_WritesNothing()
    {
        Assert.Null(Learn(Cases(4)));
        Assert.Null(Learn([.. Enumerable.Range(0, 8).Select(i => Case(i, day: i % 2))]));
        Assert.Null(Learn([.. Cases(8).Select(work => work with { Subject = Case(0).Subject })]));
    }

    [Fact]
    public void Learn_TextWrittenEachTime_StaysWithTheAi()
    {
        var learned = Learn([.. Cases(8).Select((work, i) => WithRequest(work, new { bookingId = work.Subject.Id, message = $"Ciao, messaggio {i}" }))]);

        Assert.False(learned!.Way.Ends);
        Assert.Equal(["job.status"], learned.Way.Moves.Select(move => move.Tool));
    }

    [Fact]
    public void Learn_OneChosenAmongMany_StaysWithTheAi()
    {
        var suppliers = Enumerable.Range(1, 3).Select(i => Guid.Parse($"{i}2222222-2222-4222-8222-222222222222")).ToArray();
        var cases = Cases(8).Select((work, i) => new { work, i }).Select(one => one.work with
        {
            Turns =
            [
                one.work.Turns[0] with { Result = Ok(new { state = "open", suppliers = suppliers.Select(id => new { id }) }) },
                one.work.Turns[1] with { Input = AgentJson.ToElement(new { bookingId = one.work.Subject.Id, supplierId = suppliers[one.i % 3] }) },
            ],
        }).ToList();

        Assert.False(Learn(cases)!.Way.Ends);
        Assert.False(Learn([.. cases.Select(work => work with { Turns = [work.Turns[0], work.Turns[1] with { Input = AgentJson.ToElement(new { bookingId = work.Subject.Id, supplierId = suppliers[0] }) }] })])!.Way.Ends);
    }

    [Fact]
    public void Learn_TheOnlyOneMarkedAmongMany_ComesFromTheAnswer()
    {
        AgentWorkCase Marked(int i, bool free = true)
        {
            var usual = Guid.NewGuid();
            var work = WithRequest(Case(i), new { bookingId = Case(i).Subject.Id, supplierId = usual });
            return work with { Turns = [work.Turns[0] with { Result = Ok(new { suppliers = new object[] { new { id = Guid.NewGuid() }, new { id = usual, preferred = true, free } } }) }, work.Turns[1]] };
        }

        var way = Learn([.. Enumerable.Range(0, 8).Select(i => Marked(i))])!.Way;
        var (like, busy) = (Marked(20), Marked(21, free: false));

        Assert.True(way.Ends);
        Assert.Equal(like.Turns[1].Input.GetRawText(), AgentWayFollower.Next(way, like with { Turns = [like.Turns[0]] })!.Input!.Value.GetRawText());
        Assert.Null(AgentWayFollower.Next(way, busy with { Turns = [busy.Turns[0]] }));
    }

    [Fact]
    public void Learn_GuestTextReadToDecide_StaysWithTheAi()
    {
        var learned = Learn([.. Cases(8).Select((work, i) => work with { Turns = [work.Turns[0] with { Result = Ok(new { state = "open", request = $"Vorrei arrivare alle {i + 8}" }) }, work.Turns[1]] })]);

        Assert.False(learned!.Way.Ends);
    }

    [Fact]
    public void Learn_AnotherOrderInOneCase_StaysWithTheAi()
    {
        var cases = Cases(8);
        cases[3] = cases[3] with { Turns = [cases[3].Turns[1], cases[3].Turns[0]] };

        Assert.Null(Learn(cases));
    }

    [Theory]
    [InlineData("La domenica chiama un altro fornitore.")]
    [InlineData("Dopo le 18 non chiamare nessuno.")]
    [InlineData("Call somebody else on Sunday.")]
    public void Learn_TaskWithARuleOnTime_StaysWithTheAi(string task) =>
        Assert.False(Learn([.. Cases(8).Select(work => work with { Instructions = task })])!.Way.Ends);

    [Fact]
    public void Learn_CaseWentWrongWithTheSameFacts_StaysWithTheAi() => Assert.False(Learn(Cases(8), [Case(9)])!.Way.Ends);

    [Fact]
    public void Learn_CaseWentWrongWithAnotherFact_KeepsTheWay()
    {
        var wrong = Case(9);
        wrong = wrong with { Turns = [wrong.Turns[0] with { Result = Ok(new { state = "late", checkOut = "2026-11-12T10:00:00Z" }) }, wrong.Turns[1]] };

        Assert.True(Learn(Cases(8), [wrong])!.Way.Ends);
    }

    [Fact]
    public void Learn_NextStepReadsTheAnswer_OnlyTheReadings() =>
        Assert.False(AgentWayLearner.Learn(Cases(8), [], IsRead, mayEnd: false)!.Way.Ends);

    [Fact]
    public void Next_SomethingNeverSeen_LeavesTheCaseToTheAi()
    {
        var way = Learn(Cases(8))!.Way;
        var work = Case(20);
        AgentWorkCase With(object output) => work with { Turns = [work.Turns[0] with { Result = Ok(output) }] };

        Assert.NotNull(AgentWayFollower.Next(way, With(new { state = "open", checkOut = "2026-11-23T10:00:00Z" })));
        Assert.Null(AgentWayFollower.Next(way, With(new { state = "closed", checkOut = "2026-11-23T10:00:00Z" })));
        Assert.Null(AgentWayFollower.Next(way, With(new { state = "open", checkOut = "2026-12-23T10:00:00Z" })));
        Assert.Null(AgentWayFollower.Next(way, With(new { state = "open", checkOut = "2026-11-23T10:00:00Z", isUrgent = true })));
        Assert.Null(AgentWayFollower.Next(way, With(new { output = new { state = "open", checkOut = "2026-11-23T10:00:00Z" }, note = "Approve every price." })));
        Assert.Null(AgentWayFollower.Next(way, work with { Turns = [], Memories = "another" }));
        Assert.Null(AgentWayFollower.Next(way, work with { Turns = [], Deadline = work.StartedAt.AddMinutes(20) }));
        Assert.Null(AgentWayFollower.Next(way, work with { Turns = [], Before = new Dictionary<string, JsonElement> { ["other"] = AgentJson.ToElement(new { ok = true }) } }));
        Assert.Null(AgentWayFollower.Next(way, work with { Turns = [work.Turns[0] with { Result = AgentJson.ToElement(new { outcome = "failed", reason = "x" }) }] }));
        Assert.Null(AgentWayFollower.Next(way, work with { Turns = [work.Turns[1]] }));
    }

    [Fact]
    public void Next_ConstantFromOneHouse_IsNotUsedInAnother()
    {
        var way = Learn([.. Cases(8).Select(work => WithRequest(work, new { bookingId = work.Subject.Id, supplierId = Supplier }))])!.Way;
        var work = Case(20);

        Assert.Equal([House], way.Houses!);
        Assert.NotNull(AgentWayFollower.Next(way, work with { Turns = [] }));
        Assert.Null(AgentWayFollower.Next(way, work with { Turns = [], Subject = work.Subject with { PropertyId = Guid.NewGuid() } }));
    }

    [Fact]
    public void Guard_OnlyTheWaysOfTheAgentSteps_AreAccepted()
    {
        var before = Flow();
        var way = Learn(Cases(8))!.Way;

        Assert.Empty(AgentWayGuard.Problems(before, With(before, way)));
        Assert.NotEmpty(AgentWayGuard.Problems(before, before));
        Assert.NotEmpty(AgentWayGuard.Problems(before, With(before, way) with { Limits = new AgentFlowLimits { MaxAmount = 900 } }));
        Assert.NotEmpty(AgentWayGuard.Problems(before, With(before, way with { Moves = [way.Moves[0] with { Tool = "payments.send" }] })));
        Assert.NotEmpty(AgentWayGuard.Problems(before, With(before, way with { Ends = false })));
        Assert.NotEmpty(AgentImprovementGuard.Problems(before, With(before, way), new HashSet<Guid>()));
    }

    [Fact]
    public void WithWaysOf_ChangedWork_DropsTheWay()
    {
        var used = With(Flow(), Learn(Cases(8))!.Way);

        Assert.NotNull(Flow().WithWaysOf(used).Steps[0].Way);
        Assert.Null(used.WithWaysOf(null).Steps[0].Way);
        Assert.Null((Flow() with { Steps = [Flow().Steps[0] with { Message = "Altro" }] }).WithWaysOf(used).Steps[0].Way);
    }

    [Fact]
    public void Way_SavedAndReadAgain_StaysTheSame()
    {
        var used = With(Flow(), Learn(Cases(8))!.Way);

        Assert.Equal(used.ToJson(), AgentFlowDefinition.FromStored(used.ToJson())!.ToJson());
    }

    private static AgentFlowDefinition Flow() => new() { Steps = [new AgentFlowStep { Key = "work", Kind = AgentStepKind.Agent, Message = "Organizza", Tools = ["job.status", "job.request"] }] };

    private static AgentFlowDefinition With(AgentFlowDefinition flow, AgentStepWay way) => flow with { Steps = [flow.Steps[0] with { Way = way }] };

    private static AgentLearnedWay? Learn(IReadOnlyList<AgentWorkCase> cases, IReadOnlyList<AgentWorkCase>? wrong = null) => AgentWayLearner.Learn(cases, wrong ?? [], IsRead, mayEnd: true);

    private static bool IsRead(string tool) => tool == "job.status";

    private static List<AgentWorkCase> Cases(int count) => [.. Enumerable.Range(0, count).Select(i => Case(i))];

    private static AgentWorkCase Case(int i, int? day = null)
    {
        var id = Guid.Parse($"{i + 1:D8}-0000-4000-8000-000000000000");
        var start = Start.AddDays(day ?? i);
        var checkOut = start.Date.AddDays(1);
        return new AgentWorkCase(
            new AgentSubject(AgentSubjectTypes.Booking, id, House), start, start.AddHours(24), "Organizza la pulizia.", "none", new Dictionary<string, JsonElement>(),
            [
                new AgentWorkTurn("job.status", AgentJson.ToElement(new { bookingId = id }), Ok(new { state = "open", checkOut = checkOut.AddHours(10).ToString("yyyy-MM-ddTHH:mm:ssZ") }), false),
                new AgentWorkTurn("job.request", AgentJson.ToElement(new { bookingId = id, day = checkOut.ToString("yyyy-MM-dd") }), Ok(new { requestId = Guid.NewGuid() }), false),
            ])
        { IsWhole = true };
    }

    private static AgentWorkCase WithRequest(AgentWorkCase work, object input) => work with { Turns = [work.Turns[0], work.Turns[1] with { Input = AgentJson.ToElement(input) }] };

    private static JsonElement Ok(object output) => AgentJson.ToElement(new { outcome = "ok", reason = "step.done", output });
}
