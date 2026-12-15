namespace Casazen.Core.Services;

public sealed record WhatsAppMedia(string Id, string Kind, string? MimeType, string? FileName);

public sealed record WhatsAppMediaFile(Stream Content, string ContentType, string FileName, bool Inline);

public static class WhatsAppMediaRules
{
    // Meta's own cap is 100 MB, for documents.
    public const long MaxBytes = 100L * 1024 * 1024;

    public const string OctetStream = "application/octet-stream";

    public static IReadOnlyList<string> Kinds { get; } = ["image", "video", "audio", "document", "sticker"];

    private static readonly HashSet<string> Displayable = new(StringComparer.Ordinal)
    {
        "image/jpeg", "image/png", "image/webp",
        "video/mp4", "video/3gpp",
        "audio/aac", "audio/amr", "audio/mpeg", "audio/mp4", "audio/ogg",
    };

    public static string? KindOf(string? type) =>
        type is not null && Kinds.Contains(type, StringComparer.Ordinal) ? type : null;

    public static string ContentTypeOf(string? mimeType)
    {
        var type = mimeType?.Split(';')[0].Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(type) || type.Length > 128 || type.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '+' or '-'))
            ? OctetStream
            : type;
    }

    // Anything that is not a picture, a video or a sound is served only as a download: a document from a contact must never run in the app's origin.
    public static bool IsDisplayable(string contentType) => Displayable.Contains(contentType);

    public static string? CleanFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var clean = new string(Path.GetFileName(name.Trim()).Where(c => !char.IsControl(c) && c is not ('"' or '\\' or '/')).ToArray()).Trim();
        if (clean.Length == 0)
            return null;
        return clean.Length <= 255 ? clean : clean[..255];
    }

    public static string DefaultFileName(string kind, string contentType)
    {
        var extension = contentType switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "video/mp4" => ".mp4",
            "video/3gpp" => ".3gp",
            "audio/ogg" => ".ogg",
            "audio/mpeg" => ".mp3",
            "audio/mp4" => ".m4a",
            "audio/aac" => ".aac",
            "audio/amr" => ".amr",
            "application/pdf" => ".pdf",
            _ => string.Empty,
        };
        return $"whatsapp-{kind}{extension}";
    }

    public static string StorageKey(Guid orgId, Guid threadId, Guid messageId) =>
        $"whatsapp-media/{orgId:N}/{threadId:N}/{messageId:N}";
}
