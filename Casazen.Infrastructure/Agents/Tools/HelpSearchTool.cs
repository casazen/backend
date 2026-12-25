using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record HelpSearchInput(string Question, string? Language);

/// <summary>What CasaZen can do, for who has to answer «can it do this?» without guessing.</summary>
public sealed class HelpSearchTool(IProductKnowledge knowledge) : AgentTool<HelpSearchInput>
{
    private const int MostArticles = 5;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "help.search", 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": {
            "question": { "type": "string", "minLength": 2, "maxLength": 300, "description": "What to look for, in the words of the person." },
            "language": { "type": "string", "enum": ["it", "en"], "description": "The language of the question. Italian when it is missing." }
          },
          "required": ["question"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Looks in the guide of CasaZen: what it can do, how a part of the work is done, which automations are ready. An empty answer means that the guide says nothing about it: say so.");

    protected override Task<AgentToolResult> ExecuteAsync(HelpSearchInput input, AgentToolCall call, CancellationToken ct)
    {
        var english = input.Language == "en";
        return Task.FromResult(Done(new
        {
            articles = knowledge.Search(input.Question, english ? "en" : "it", MostArticles)
                .Select(article => new { kind = article.Kind, title = english ? article.Title.En : article.Title.It, text = english ? article.Text.En : article.Text.It })
                .ToList(),
        }));
    }
}
