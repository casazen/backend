using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>The cases somebody checked, in the shape a model is taught with: one conversation for each line. Requests and answers are invented; the exam and the control group are never among them.</summary>
internal static class EvaluationConversations
{
    private const string Role = "You are the Builder of CasaZen, for people who manage holiday homes. Turn the request into the simplest thing CasaZen can do: a page, one action, a flow, a question or a clear no. Answer in JSON.";

    /// <param name="answers">The last right answer of each case.</param>
    public static string Of(IReadOnlyDictionary<string, string> answers)
    {
        var requests = KnowledgeLibrary.Cases.Where(known => known.Split == KnowledgeCase.Train).Select(known => (known.Id, known.Text)).Concat(AgentRequestExamples.All.Select(example => (example.Id, example.Text)));
        return string.Concat(requests.Where(request => answers.ContainsKey(request.Id)).Select(request => AgentJson.Serialize(new
        {
            messages = new object[]
            {
                new { role = "system", content = Role },
                new { role = "user", content = request.Text },
                new { role = "assistant", content = answers[request.Id] },
            },
        }) + "\n"));
    }
}
