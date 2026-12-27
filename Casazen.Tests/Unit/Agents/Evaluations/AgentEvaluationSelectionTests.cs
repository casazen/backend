using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public class AgentEvaluationSelectionTests
{
    [Theory]
    [InlineData("train", "train")]
    [InlineData(" TRAIN@2/4 , family = pulizie.ritardo+soggiorni , case=a-01, times=3, against=giro-1+giro-2", "train@2/4,family=pulizie.ritardo+soggiorni,case=a-01,times=3,against=giro-1+giro-2")]
    [InlineData("train,case=a-01,model=qwen/qwen3-32b:latest,against=giro-1", "train,case=a-01,model=qwen/qwen3-32b:latest,against=giro-1")]
    [InlineData("train,case=a-01, format = schema ,against=giro-1", "train,case=a-01,format=schema,against=giro-1")]
    [InlineData("control,format=object", "control,format=object")]
    [InlineData("exam@1/1", "exam")]
    [InlineData("exam,times=2,model=other-model,format=schema", "exam,times=2,model=other-model,format=schema")]
    [InlineData("small", "small")]
    public void Parse_WhatIsWritten_IsUnderstood(string written, string read)
    {
        var selection = AgentEvaluationSelection.Parse(written);

        Assert.Equal(read, selection?.ToString());
        Assert.Equal(read, AgentEvaluationSelection.Parse(read)?.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("9")]
    [InlineData("train@0/4")]
    [InlineData("train@5/4")]
    [InlineData("train@1/99")]
    [InlineData("train,times=0")]
    [InlineData("train,times=6")]
    [InlineData("train,family=")]
    [InlineData("train,family=a b")]
    [InlineData("train,colour=blue")]
    [InlineData("train,model=")]
    [InlineData("train,model=a model")]
    [InlineData("train,format=xml")]
    [InlineData("train,format=")]
    [InlineData("full,format=schema")]
    [InlineData("full,model=other")]
    [InlineData("small@1/2")]
    [InlineData("exam@1/2")]
    [InlineData("exam,case=a-01")]
    [InlineData("exam,family=pulizie")]
    [InlineData("exam,case=a-01,times=5")]
    [InlineData("full,times=2")]
    public void Parse_AnythingElse_IsNothing(string written) => Assert.Null(AgentEvaluationSelection.Parse(written));

    [Fact]
    public void Of_Blocks_TakeEveryCaseOnce()
    {
        var all = Keys("train");
        var blocks = Enumerable.Range(1, 3).SelectMany(block => Keys($"train@{block}/3")).ToList();

        Assert.Equal(20, all.Count);
        Assert.Equal(all.Order(), blocks.Order());
        Assert.InRange(Keys("train@1/3").Count, 6, 7);
    }

    [Fact]
    public void Of_AFamilyOrACaseManyTimes_HasOneTrialForEachTime()
    {
        var trials = EvaluationCatalog.Of(AgentEvaluationSelection.Parse("train,family=area1,times=3")!, Written);

        Assert.All(trials, trial => Assert.Equal("area1", trial.Study!.Area));
        Assert.All(trials.GroupBy(trial => trial.Key), one => Assert.Equal([1, 2, 3], one.Select(trial => trial.Study!.Repetition)));
        Assert.Equal(["caso-3"], Keys("train,case=caso-3+caso-99"));
        Assert.Empty(Keys("train,family=area"));
    }

    [Fact]
    public void Of_ThePilot_HasAlsoTheRequestsThatWereThere() =>
        Assert.Subset(EvaluationCatalog.Of(new AgentEvaluationSelection(AgentEvaluationSet.Pilot)).Select(played => played.Key).ToHashSet(), AgentRequestExamples.All.Select(example => example.Id).ToHashSet());

    [Fact]
    public void Of_TheExam_IsSecret()
    {
        var exam = EvaluationCatalog.Of(new AgentEvaluationSelection(AgentEvaluationSet.Exam));

        Assert.NotEmpty(exam);
        Assert.All(exam, played => Assert.True(played.Study!.IsSecret));
    }

    private static readonly List<KnowledgeCase> Written =
    [
        .. Enumerable.Range(0, 20).Select(number => new KnowledgeCase { Id = $"caso-{number}", Family = $"area{number % 4}.una", Split = KnowledgeCase.Train, Text = "x", Outcome = "asking" }),
        new KnowledgeCase { Id = "altro", Family = "area1.una", Split = KnowledgeCase.Control, Text = "x", Outcome = "asking" },
    ];

    private static List<string> Keys(string selection) => [.. EvaluationCatalog.Of(AgentEvaluationSelection.Parse(selection)!, Written).Select(played => played.Key)];
}
