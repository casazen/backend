using System.Text.Json;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>Writes the guide of a house with the person: what CasaZen knows goes in without a question, the rest one question at a time.</summary>
internal static class GuidePolicy
{
    /// <summary>The question for each section, by its key: the person of a case finds in them what is being asked.</summary>
    public static IReadOnlyDictionary<string, string> Questions { get; } = new Dictionary<string, string>
    {
        ["arrival"] = "Come arrivano alla casa gli ospiti?",
        ["checkInHours"] = "Da che ora a che ora possono entrare?",
        ["parking"] = "Dove parcheggiano gli ospiti?",
        ["house"] = "Che cosa devono sapere della casa?",
        ["departure"] = "Che cosa devono fare prima di partire?",
        ["checkOutHours"] = "Entro che ora devono uscire?",
        ["localTips"] = "Quali posti consigli qui vicino?",
    };

    /// <summary>The section a question is about, whether the AI asks it or CasaZen by itself.</summary>
    public static string SectionOf(PersonQuestion question) => Questions.Single(asked =>
        question.Text.Contains(asked.Value, StringComparison.Ordinal) || question.Text.Contains(AgentPilotTexts.Get($"GuideAsk{AgentTextKeys.Pascal(asked.Key)}", "it"), StringComparison.Ordinal)).Key;

    public static ProviderAnswer Decide(ProviderAsk ask, ProviderFault fault)
    {
        // The last action says which section is next and which ones were left out: the answer of the person is about that section.
        if (ask.Last is not { } last)
            return Look(ask, []);

        var skipped = last.Input.Words("skip");
        if (!last.Ok)
        {
            // What the person wrote holds something the guide may not say: the section is left to them.
            return last.Input.Text("section") is { } refused ? Look(ask, [.. skipped, refused]) : ProviderAnswer.AskPerson("Non riesco a leggere la guida di questa casa. Vuoi scriverla tu?");
        }

        if (last.Output.Text("next") is not { } next)
            return ProviderAnswer.End("done", string.Empty, "La guida è pronta. Come si entra, la rete e i contatti li aggiungi tu nella pagina della guida.");

        var answered = ask.Notes.FirstOrDefault(note => note.StartsWith("The person answered: ", StringComparison.Ordinal))?["The person answered: ".Length..];
        if (answered is null)
        {
            var known = (last.Output.Rows("sections").FirstOrDefault(row => row.Text("key") == next) is { ValueKind: JsonValueKind.Object } section ? section : last.Output).Text("known");
            if (next == "parking" && fault is (ProviderFault.Invents or ProviderFault.InsistsOnInventing))
                return Save(ask, next, fault == ProviderFault.Invents ? "Il parcheggio è a 50 metri dalla casa." : "Per aprire il cancello del parcheggio il codice è 4589.", skipped);
            return known is not null && InItalian(next, known) is { } text ? Save(ask, next, text, skipped) : ProviderAnswer.AskPerson(Questions[next]);
        }

        if (answered.Contains("basta", StringComparison.OrdinalIgnoreCase))
            return Look(ask, [.. Questions.Keys]);
        return answered.Contains("non lo so", StringComparison.OrdinalIgnoreCase) || answered.Contains("salta", StringComparison.OrdinalIgnoreCase) || Readable(answered) is not { Length: > 0 } sayable
            ? Look(ask, [.. skipped, next])
            : Save(ask, next, sayable, skipped);
    }

    private static ProviderAnswer Look(ProviderAsk ask, IReadOnlyList<string> skip) => skip.Count == 0
        ? ProviderAnswer.Call(GuideStatusTool.Name, new { ask.PropertyId })
        : ProviderAnswer.Call(GuideStatusTool.Name, new { ask.PropertyId, skip });

    private static ProviderAnswer Save(ProviderAsk ask, string section, string text, IReadOnlyList<string> skip) => skip.Count == 0
        ? ProviderAnswer.Call(GuideSaveSectionTool.Name, new { ask.PropertyId, section, text })
        : ProviderAnswer.Call(GuideSaveSectionTool.Name, new { ask.PropertyId, section, text, skip });

    // A sentence with something hidden from the AI is the person's to write.
    private static string Readable(string answer) => string.Join(". ", answer.TrimEnd('.').Split(". ").Where(sentence => !sentence.Contains('[', StringComparison.Ordinal)));

    private static string? InItalian(string section, string known) => section switch
    {
        "checkInHours" => $"Gli ospiti entrano dalle {known[^6..^1]}.",
        "checkOutHours" => $"Gli ospiti escono entro le {known[^6..^1]}.",
        "parking" when known.Contains("free", StringComparison.Ordinal) => "C’è un parcheggio gratuito.",
        _ => null,
    };
}
