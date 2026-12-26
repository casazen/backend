using System.Text.Json;
using System.Text.Json.Serialization;

namespace Casazen.Infrastructure.Agents.Services.Knowledge;

/// <summary>What the Builder was taught and the cases it is tried on, read from the files compiled in the assembly: one object for each line.</summary>
public static class KnowledgeLibrary
{
    private const string Root = "Casazen.Infrastructure.Agents.Knowledge.";

    // A name written wrong would be a rule nobody applies.
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private static readonly Lazy<IReadOnlyList<KnowledgeCard>> AllCards = new(() => ReadAll<KnowledgeCard>("Cards."));
    private static readonly Lazy<IReadOnlyList<KnowledgeCase>> AllCases = new(() => ReadAll<KnowledgeCase>("Cases."));

    public static IReadOnlyList<KnowledgeCard> Cards => AllCards.Value;

    public static IReadOnlyList<KnowledgeCase> Cases => AllCases.Value;

    internal static IReadOnlyList<T> Read<T>(string name, TextReader lines)
    {
        var read = new List<T>();
        for (var number = 1; lines.ReadLine() is { } line; number++)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                read.Add(JsonSerializer.Deserialize<T>(line, Strict) ?? throw new JsonException("The line is empty."));
            }
            catch (JsonException failure)
            {
                throw new InvalidOperationException($"{name}, line {number}: {failure.Message}", failure);
            }
        }

        return read;
    }

    private static IReadOnlyList<T> ReadAll<T>(string folder)
    {
        var assembly = typeof(KnowledgeLibrary).Assembly;
        var names = assembly.GetManifestResourceNames().Where(name => name.StartsWith(Root + folder, StringComparison.Ordinal)).Order(StringComparer.Ordinal);
        return
        [
            .. names.SelectMany(name =>
            {
                using var lines = new StreamReader(assembly.GetManifestResourceStream(name)!);
                return Read<T>(name[Root.Length..], lines);
            }),
        ];
    }
}
