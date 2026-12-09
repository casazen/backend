using Casazen.Core.Services;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Documents;

/// <summary>
/// Reads a company logo for a PDF from CasaZen's own public bucket only: a URL outside it is never fetched (no request to an address a user typed), and only a PNG
/// or a JPEG of reasonable size is drawn.
/// </summary>
public sealed class DocumentLogoReader(IFileStorage storage, ILogger<DocumentLogoReader> logger)
{
    public const int MaxBytes = 1024 * 1024;

    public async Task<byte[]?> ReadAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || storage.TryGetPublicKey(url) is not { } key)
            return null;

        try
        {
            await using var stream = await storage.OpenReadAsync(StorageBucket.Public, key, ct);
            if (stream is null)
                return null;

            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            return IsPng(bytes) || IsJpeg(bytes) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException)
        {
            logger.LogWarning(ex, "The logo {Key} could not be read for a document", key);
            return null;
        }
    }

    public static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length > 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

    public static bool IsJpeg(ReadOnlySpan<byte> bytes) => bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
}
