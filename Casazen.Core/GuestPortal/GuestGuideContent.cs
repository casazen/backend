using System.Text.Json.Serialization;

namespace Casazen.Core.GuestPortal;

public sealed record GuestGuideSection(Guid Id, string Title, string? Text);
public sealed record GuestGuideMedia(Guid Id, string Section, string Name, string ContentType);

public sealed record GuestGuideContent(GuestGuideSection[] Sections, GuestGuideMedia[] Media)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, GuestGuideBlock[]>? Layout { get; init; }

    public static readonly GuestGuideContent Empty = new([], []);

    private static readonly string[] Fields =
        ["arrival", "checkInHours", "house", "departure", "checkOutHours", "parking", "contacts", "localTips", "access", "wifi"];

    public bool IsValid()
    {
        if (Sections is not { Length: <= 16 } || Media is not { Length: <= 24 })
            return false;

        var keys = Fields.ToHashSet(StringComparer.Ordinal);
        foreach (var section in Sections)
        {
            if (section is null || section.Id == Guid.Empty || !keys.Add(section.Id.ToString("D"))
                || string.IsNullOrWhiteSpace(section.Title) || section.Title.Length > 100 || section.Text?.Length > 2000)
                return false;
        }

        var ids = new HashSet<Guid>();
        return Media.All(file => file is not null && file.Id != Guid.Empty && ids.Add(file.Id) && keys.Contains(file.Section)
            && !string.IsNullOrWhiteSpace(file.Name) && file.Name.Length <= 180
            && file.ContentType is "image/jpeg" or "image/png" or "image/webp" or "video/mp4")
            && (Layout is null || Layout.All(pair => keys.Contains(pair.Key) && pair.Value is { Length: > 0 and <= 2001 }
                && pair.Value.All(block => block is not null && block.IsValid(pair.Key, Media))
                && pair.Value.Sum(block => (long)block.Runs.Sum(run => run.Size)) + pair.Value.Length - 1 <= 2000)
                && Layout.Values.SelectMany(blocks => blocks).SelectMany(block => block.Runs).Count(run => run.Src is not null) + Media.Length <= 24)
            && Sections.All(s => !string.IsNullOrWhiteSpace(s.Text) || Media.Any(m => m.Section == s.Id.ToString("D"))
                || Layout?.GetValueOrDefault(s.Id.ToString("D"))?.Any(b => b.Runs.Any(r => r.Src is not null)) == true);
    }

    public GuestGuideContent WithoutSections(params string[] fields) =>
        this with
        {
            Media = Media.Where(m => !fields.Contains(m.Section)).ToArray(),
            Layout = Layout?.Where(p => !fields.Contains(p.Key)).ToDictionary(),
        };

    public GuestGuideContent RemapFiles(Dictionary<Guid, Guid> ids) => this with
    {
        Layout = Layout?.ToDictionary(p => p.Key, p => p.Value.Select(block => block with
        {
            Runs = block.Runs.Select(run => run.File is { } id && ids.TryGetValue(id, out var stored)
                ? run with { File = stored } : run).ToArray(),
        }).ToArray()),
    };
}
