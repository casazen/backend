using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents;
using Casazen.Web.Agents.DTOs;

namespace Casazen.Web.Agents.Mapping;

public static class AgentLearningDtoMapper
{
    public static AgentMemoryDto Memory(AgentMemoryView memory)
    {
        ArgumentNullException.ThrowIfNull(memory);

        var culture = CultureInfo.CurrentUICulture;
        return new AgentMemoryDto(
            memory.Id,
            AgentDtoMapper.NameOf(memory.Scope),
            memory.Subject is { } subject ? new AgentMemorySubjectDto(subject.Type, subject.Id, subject.Label ?? string.Empty) : null,
            AgentLearningTexts.Memory(memory.Value, memory.Subject?.Label, culture) ?? string.Empty,
            AgentLearningTexts.Source(memory.Value, culture) ?? AgentDtoMapper.NameOf(memory.Source),
            AgentDtoMapper.NameOf(memory.Status),
            memory.Source == AgentMemorySource.Operator ? memory.CreatedAt : memory.DecidedAt ?? memory.CreatedAt,
            memory.HasChosenExpiry ? memory.ExpiresAt : null,
            memory.ConflictsWith,
            memory.AuthorName,
            memory.ByReader,
            memory.HasChosenExpiry ? null : memory.ExpiresAt,
            memory.Setting is { } setting ? new AgentMemorySettingDto(setting.Code, setting.Current, setting.Url) : null,
            memory.LastUsedAt);
    }

    public static AgentSuggestionDto Suggestion(AutomationSuggestionView suggestion)
    {
        ArgumentNullException.ThrowIfNull(suggestion);

        var (pattern, names, culture) = (suggestion.Pattern, suggestion.Names, CultureInfo.CurrentUICulture);
        return new AgentSuggestionDto(
            suggestion.Id,
            suggestion.Signature,
            AgentLearningTexts.Title(pattern, names, culture),
            AgentLearningTexts.Detail(pattern, names, culture),
            pattern.Count,
            pattern.WindowDays,
            AgentDtoMapper.NameOf(suggestion.Kind),
            AgentLearningTexts.When(pattern, names, culture),
            AgentLearningTexts.What(pattern, names, culture),
            AgentDtoMapper.NameOf(suggestion.Status));
    }
}
