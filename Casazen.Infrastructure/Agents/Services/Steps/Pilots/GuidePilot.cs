using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Services;
using Casazen.Core.Search;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Infrastructure.Agents.Services.Steps.Pilots.AgentPilotMove;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

/// <summary>The guide of a house by questions: the code knows which section comes next, what CasaZen already knows of it and what to ask. The AI only writes what the person tells.</summary>
internal static partial class GuidePilot
{
    private static readonly HashSet<string> Skips = new(StringComparer.Ordinal)
    {
        "non lo so", "non so", "boh", "salta", "saltala", "passa", "niente", "nulla", "nessuno", "i don t know", "i do not know", "don t know", "skip", "skip it", "pass", "nothing", "none",
    };

    private static readonly HashSet<string> Stops = new(StringComparer.Ordinal) { "basta", "basta cosi", "fermati", "stop", "enough", "that s enough", "that s all" };

    public static AgentPilotMove? NextOf(AgentPilotCase given)
    {
        if (given is not { SubjectType: AgentSubjectTypes.Property, PropertyId: { } propertyId } || !given.Has(GuideStatusTool.Name) || !given.Knows(AgentStaySkillNames.WriteGuide))
            return null;
        if (given.Last is not { } last)
            return Look(propertyId, []);
        if (given is not { Language: { } language, HouseHasRules: false } || last.Tool is not (GuideStatusTool.Name or GuideSaveSectionTool.Name) || !given.Has(GuideSaveSectionTool.Name))
            return null;

        var skipped = last.Input.WordsAt("skip");
        if (!last.Ok)
        {
            // What the person wrote holds something the guide may not say: the section is left to them.
            return last.Reason == GuideToolCodes.PrivateData && last.Input.TextAt("section") is { } refused ? Look(propertyId, [.. skipped, refused]) : null;
        }

        if (last.Output.TextAt("next") is not { } next)
            return last.Output.At("propertyId") is null ? null : Done(AgentPilotTexts.Get("GuideDone", language));
        if (given is { PersonSaid: { } said, HasReadSince: false })
        {
            var words = SearchText.Fold(said).Trim();
            return Stops.Contains(words) ? Look(propertyId, [.. GuideSections.All.Select(section => section.Key)])
                : Skips.Contains(words) ? Look(propertyId, [.. skipped, next])
                : null;
        }

        var known = last.Output.RowsAt("sections").FirstOrDefault(row => row.TextAt("key") == next).TextAt("known") ?? last.Output.TextAt("known");
        if (known is null)
            return Ask(AgentPilotTexts.Get($"GuideAsk{AgentTextKeys.Pascal(next)}", language));
        return Told(next, known, language) is { } text ? Save(propertyId, next, text, skipped) : null;
    }

    private static AgentPilotMove Look(Guid propertyId, IReadOnlyList<string> skip) =>
        skip.Count == 0 ? Do(GuideStatusTool.Name, new { propertyId }) : Do(GuideStatusTool.Name, new { propertyId, skip });

    private static AgentPilotMove Save(Guid propertyId, string section, string text, IReadOnlyList<string> skip) =>
        skip.Count == 0 ? Do(GuideSaveSectionTool.Name, new { propertyId, section, text }) : Do(GuideSaveSectionTool.Name, new { propertyId, section, text, skip });

    // The hours and the parking are the only things CasaZen knows whole: the rules of the house are words of a person, and the AI puts them together.
    private static string? Told(string section, string known, string language)
    {
        var hours = Hour().Matches(known).Select(match => match.Value).ToList();
        return (section, hours.Count) switch
        {
            ("checkInHours", 2) => string.Format(CultureInfo.InvariantCulture, AgentPilotTexts.Get("GuideEnterBetween", language), hours[0], hours[1]),
            ("checkInHours", 1) => string.Format(CultureInfo.InvariantCulture, AgentPilotTexts.Get("GuideEnterFrom", language), hours[0]),
            ("checkOutHours", 1) => string.Format(CultureInfo.InvariantCulture, AgentPilotTexts.Get("GuideLeaveBy", language), hours[0]),
            ("parking", _) => known switch
            {
                GuideSections.FreeParking => AgentPilotTexts.Get("GuideFreeParking", language),
                GuideSections.PaidParking => AgentPilotTexts.Get("GuidePaidParking", language),
                GuideSections.Garage => AgentPilotTexts.Get("GuideGarage", language),
                _ => null,
            },
            _ => null,
        };
    }

    [GeneratedRegex(@"\d{2}:\d{2}")]
    private static partial Regex Hour();
}
