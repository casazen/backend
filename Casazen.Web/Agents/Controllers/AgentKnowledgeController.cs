using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Search;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

/// <summary>What CasaZen can do, in answer to a question. An empty list means that nothing it knows speaks of it.</summary>
[ApiController]
[Route("api/agents/knowledge")]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentKnowledgeController(IProductKnowledge knowledge) : ControllerBase
{
    private const int LongestQuestion = 300;
    private const int MostArticles = 5;

    [HttpGet]
    public ActionResult<IReadOnlyList<AgentKnowledgeArticleDto>> Search([FromQuery] string? q)
    {
        var question = q?.Trim() ?? string.Empty;
        if (question.Length < SearchText.MinQueryLength)
            return this.ApiProblem(StatusCodes.Status400BadRequest, SearchErrorCodes.QueryTooShort, SearchErrorCodes.QueryTooShortMessageKey, SearchText.MinQueryLength);
        if (question.Length > LongestQuestion)
            return this.ApiProblem(StatusCodes.Status400BadRequest, SearchErrorCodes.QueryTooLong, SearchErrorCodes.QueryTooLongMessageKey, LongestQuestion);

        var english = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
        return Ok(knowledge.Search(question, english ? "en" : "it", MostArticles)
            .Select(article => new AgentKnowledgeArticleDto(
                article.Key, article.Kind.ToString(), english ? article.Title.En : article.Title.It, english ? article.Text.En : article.Text.It))
            .ToList());
    }
}
