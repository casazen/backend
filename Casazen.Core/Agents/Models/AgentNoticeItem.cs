using Casazen.Core.Agents.Entities;

namespace Casazen.Core.Agents.Models;

/// <summary>One line of what changed in a flow, already written in both languages: the notice stays true when the tools it speaks of are gone.</summary>
public sealed record AgentNoticeItem(AgentFlowText Title, AgentFlowText Detail)
{
    /// <summary>Who had the flow before it changed hands. Only the identifier is kept: the name is looked up when the notice is read, as long as there is one.</summary>
    public string? PreviousOwnerId { get; init; }

    public static IReadOnlyList<AgentNoticeItem> Of(AgentFlowNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        return AgentJson.Read<List<AgentNoticeItem>>(notice.ItemsJson) ?? [];
    }

    public static string? PreviousOwnerOf(AgentFlowNotice notice) => Of(notice).Select(item => item.PreviousOwnerId).FirstOrDefault(id => id is not null);
}
