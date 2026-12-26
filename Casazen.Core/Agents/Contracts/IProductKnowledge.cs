using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// What CasaZen can do, as its own code and its published documents say it. Nothing here is written for the purpose: a function that is not in the product cannot be described, and one
/// that is switched off is not told.
/// </summary>
public interface IProductKnowledge
{
    IReadOnlyList<ProductArticle> All { get; }

    /// <summary>The articles that answer <paramref name="question"/>, the best one first. Empty when nothing does: who asks has to say so and not to invent an answer.</summary>
    /// <param name="also">Articles that are true only for who asks, like the rules of the places of their houses.</param>
    IReadOnlyList<ProductArticle> Search(string question, string language, int most, IReadOnlyList<ProductArticle>? also = null);
}

/// <param name="Key">Stable: <c>function.bookings.search</c>, <c>guide.adempimenti-e-fiscalita-operativa.presenze</c>.</param>
/// <param name="ItalianOnly">The text comes from a document that exists only in Italian: the two languages hold the same words.</param>
public sealed record ProductArticle(string Key, ProductArticleKind Kind, AgentFlowText Title, AgentFlowText Text, bool ItalianOnly = false);

public enum ProductArticleKind
{
    /// <summary>Something an agent, or the person through it, can do.</summary>
    Function,
    Specialist,

    /// <summary>An automation ready to use.</summary>
    Automation,

    /// <summary>How a part of the work is done with CasaZen.</summary>
    Guide,
}
