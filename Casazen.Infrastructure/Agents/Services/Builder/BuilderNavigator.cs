using Casazen.Core.Agents;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What is still missing to open a page: somebody or something the person has to choose, or the page itself.</summary>
internal sealed record BuilderDestination(AgentRequestResult? Result, AgentRequestName? Unknown = null, AgentRequestNameKind? Missing = null);

/// <summary>The right page, already filtered. The model says which page and which values; the address is made of what the code recognised.</summary>
internal static class BuilderNavigator
{
    public static BuilderDestination? To(SaidPage said, BuilderContext context)
    {
        if (context.Abilities.Pages.FirstOrDefault(page => page.Key == said.Key) is not { } page)
            return null;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var filter in page.Filters)
        {
            var value = said.Filters?.FirstOrDefault(item => item.Name == filter.Name)?.Value.Trim();
            if (KindOf(filter.Kind) is not { } kind)
            {
                if (value is { Length: > 0 })
                    values[filter.Name] = value;
                continue;
            }

            var name = Named(context, kind, value);
            // An identifier nobody knows says nothing to a person: it is as if the model had written none.
            if (name is null && Guid.TryParse(value, out _))
                value = null;
            name ??= (value is null or "" ? Here(context, kind) : null);
            if (name is { Id: { } id })
                values[filter.Name] = id;
            else if (name is not null || value is { Length: > 0 })
                return new BuilderDestination(null, name ?? new AgentRequestName(kind, value!, null, value!));
            else if (filter.Parameter == AgentPageFilter.InPath)
                return new BuilderDestination(null, Missing: kind);
        }

        return AgentPages.UrlOf(page, values) is { } url
            ? new BuilderDestination(new AgentRequestResult(AgentRequestResultKind.Navigation, AgentBuilderTexts.Of($"Page_{page.Key}"), Url: url))
            : null;
    }

    private static AgentRequestName? Named(BuilderContext context, AgentRequestNameKind kind, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        if (context.Refs.Name(value) is { } known)
            return known.Kind == kind ? known : null;
        if (Guid.TryParse(value, out var id))
            return context.Places.Of(kind).Concat(context.State.Names).FirstOrDefault(name => name.Kind == kind && Guid.TryParse(name.Id, out var other) && other == id);

        return context.State.Names.FirstOrDefault(name => name.Kind == kind && (Same(name.Words, value) || Same(name.Label, value)))
            ?? (BuilderDirectory.Match(context.Places.Of(kind), value) is [var only] ? only : null);
    }

    // On the page of a house «i prezzi» are the ones of that house; a person named in the conversation is the one the page is about.
    private static AgentRequestName? Here(BuilderContext context, AgentRequestNameKind kind)
    {
        if (context.State.Names.Where(name => name.Kind == kind).ToList() is [var only])
            return only;

        var place = context.State.Place;
        return kind switch
        {
            AgentRequestNameKind.House when place.PropertyId is { } house => new AgentRequestName(kind, string.Empty, house.ToString("D"), string.Empty),
            AgentRequestNameKind.Booking when place.BookingId is { } booking => new AgentRequestName(kind, string.Empty, booking.ToString("D"), string.Empty),
            _ => null,
        };
    }

    private static AgentRequestNameKind? KindOf(AgentPageFilterKind kind) => kind switch
    {
        AgentPageFilterKind.House => AgentRequestNameKind.House,
        AgentPageFilterKind.Booking => AgentRequestNameKind.Booking,
        AgentPageFilterKind.Supplier => AgentRequestNameKind.Supplier,
        AgentPageFilterKind.Owner => AgentRequestNameKind.Owner,
        _ => null,
    };

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.CurrentCultureIgnoreCase);
}
