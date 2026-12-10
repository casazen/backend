using System.Text.Json.Serialization;

namespace Casazen.Core.GuestPortal;

// Runs refer to the section's existing plain text by UTF-16 length. Chat and translations keep their plain-text contract.
public sealed record GuestGuideRun(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Size = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Style = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Href = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? File = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Src = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null)
{
    internal static bool WebUrl(string? value) => value is { Length: > 0 and <= 2048 } &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && !value.Any(char.IsControl);

    internal bool IsValid(string section, GuestGuideMedia[] media)
    {
        if (File is not null)
            return Size == 0 && Style == 0 && Href is null && Src is null && Kind is null && media.Any(m => m.Id == File && m.Section == section);
        if (Src is not null)
            return Size == 0 && Style == 0 && Href is null && Kind is "image" or "video" && WebUrl(Src);
        return Size is > 0 and <= 2000 && Style is >= 0 and <= 15 && Kind is null && (Href is null || WebUrl(Href));
    }
}

public sealed record GuestGuideBlock(string Type, GuestGuideRun[] Runs)
{
    internal bool IsValid(string section, GuestGuideMedia[] media) =>
        Type is "paragraph" or "heading2" or "heading3" or "heading4" or "bullet" or "number" or "quote" &&
        Runs is { Length: <= 2000 } && Runs.All(run => run is not null && run.IsValid(section, media));
}
