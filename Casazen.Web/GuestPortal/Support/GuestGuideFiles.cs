using System.Buffers.Binary;
using Casazen.Core.Branding;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Casazen.Web.Infrastructure;

public sealed class GuestGuideFiles(IFileStorage storage, ILogger<GuestGuideFiles> logger)
{
    public const long MaxFileBytes = 32L * 1024 * 1024;
    public const long MaxRequestBytes = 65L * 1024 * 1024;

    public async Task<GuestGuideContent?> PrepareAsync(GuestGuideContent submitted, GuestGuideContent previous,
        IFormFileCollection files, Dictionary<Guid, IFormFile> uploads, CancellationToken ct)
    {
        if (!submitted.IsValid() || files.Count > submitted.Media.Length ||
            files.Sum(f => f.Length) > 64L * 1024 * 1024)
            return null;

        var saved = previous.Media.ToDictionary(m => m.Id);
        var ids = new Dictionary<Guid, Guid>();
        var media = new List<GuestGuideMedia>();
        foreach (var item in submitted.Media)
        {
            if (saved.TryGetValue(item.Id, out var existing))
            {
                if (item != existing)
                    return null;
                media.Add(existing);
                continue;
            }

            var file = files.GetFile(item.Id.ToString("D"));
            if (file is null || file.Length is <= 0 or > MaxFileBytes)
                return null;
            await using var input = file.OpenReadStream();
            var header = new byte[Math.Min(file.Length, 128 * 1024)];
            await input.ReadExactlyAsync(header, ct);
            if (DetectType(header) != item.ContentType)
                return null;

            // Never reuse a client ID as an object key: concurrent or retried saves must write separate objects.
            var id = Guid.NewGuid();
            uploads.Add(id, file);
            ids[item.Id] = id;
            media.Add(item with { Id = id });
        }
        return uploads.Count == files.Count ? submitted.RemapFiles(ids) with { Media = media.ToArray() } : null;
    }

    internal static string? DetectType(ReadOnlySpan<byte> header)
    {
        if (ImageHeaderReader.TryRead(header) is { } image)
            return image.ContentType;
        if (header.Length < 16 || !header.Slice(4, 4).SequenceEqual("ftyp"u8))
            return null;
        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (size < 16 || size > header.Length || size % 4 != 0)
            return null;
        for (var i = 8; i < size; i += 4)
        {
            if (i == 12) continue;
            var brand = header.Slice(i, 4);
            if (brand.SequenceEqual("isom"u8) || brand.SequenceEqual("mp41"u8) || brand.SequenceEqual("mp42"u8)
                || brand.SequenceEqual("avc1"u8) || brand.SequenceEqual("iso6"u8))
                return "video/mp4";
        }
        return null;
    }

    public async Task StoreAsync(Guid propertyId, GuestGuideMedia media, IFormFile file, CancellationToken ct)
    {
        await using var input = file.OpenReadStream();
        await storage.PutAsync(StorageBucket.Private, StorageKeys.GuestGuideMedia(propertyId, media.Id), input, media.ContentType, ct);
    }

    public async Task DeleteAsync(Guid propertyId, IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            try
            {
                await storage.DeleteAsync(StorageBucket.Private, StorageKeys.GuestGuideMedia(propertyId, id), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not remove guest guide media {MediaId} from property {PropertyId}", id, propertyId);
            }
        }
    }

    public async Task<IActionResult> ReadAsync(Guid propertyId, GuestHouseGuide visibleGuide, Guid id, CancellationToken ct, bool allowRedirect = true)
    {
        var media = visibleGuide.Content?.Media.FirstOrDefault(m => m.Id == id);
        if (media is null)
            return new NotFoundResult();
        var key = StorageKeys.GuestGuideMedia(propertyId, id);
        if (allowRedirect)
        {
            var signed = await storage.GetSignedReadUrlAsync(key, TimeSpan.FromMinutes(5), null, ct);
            if (signed is not null)
                return new RedirectResult(signed.AbsoluteUri);
        }
        var stream = await storage.OpenReadAsync(StorageBucket.Private, key, ct);
        return stream is null ? new NotFoundResult() : new FileStreamResult(stream, media.ContentType) { EnableRangeProcessing = true };
    }
}
