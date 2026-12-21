using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Exceptions;
using Casazen.Core.Marketing;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Microsoft.Extensions.Logging;
using StbImageSharp;
using StbImageWriteSharp;

namespace Casazen.Infrastructure.Services;

// Instagram takes only JPEG between 4:5 and 1.91:1 and scales anything wider than 1440 px; Facebook takes the gallery formats except WebP. A photo
// that does not fit gets a JPEG copy in the public storage at the request, frozen into the post, so what the host approved is what is posted.
// Only files of our own storage are read: a URL elsewhere is never fetched, and is refused when its format cannot be told to be accepted.
public sealed class SocialMediaPreparer(IFileStorage storage, ILogger<SocialMediaPreparer> logger)
{
    private const double MinRatio = 0.8;
    private const double MaxRatio = 1.91;
    private const int MaxWidth = 1440;
    private const int MaxPixels = 40_000_000;
    private const long MaxBytes = 20 * 1024 * 1024;

    public async Task<IReadOnlyList<string>> PrepareAsync(Guid orgId, string provider, IReadOnlyCollection<string> platforms, IReadOnlyList<string> media,
        CancellationToken ct)
    {
        if (provider != SocialOptions.Meta || media.Count == 0) return media;
        var instagram = platforms.Contains(MarketingChannels.Instagram);
        var refusal = instagram ? "marketing_social_instagram_media" : "marketing_social_facebook_media";
        var prepared = new List<string>(media.Count);
        foreach (var url in media)
        {
            var extension = Extension(url);
            var jpeg = extension is ".jpg" or ".jpeg";
            var key = storage.TryGetPublicKey(url);
            if (key is null)
            {
                if (instagram && !jpeg || extension == ".webp") throw new DomainRuleException(refusal, refusal);
                prepared.Add(url);
                continue;
            }

            if (!instagram && extension != ".webp")
            {
                prepared.Add(url);
                continue;
            }

            prepared.Add(await JpegOfAsync(orgId, url, key, instagram, jpeg, refusal, ct));
        }

        return prepared;
    }

    private async Task<string> JpegOfAsync(Guid orgId, string url, string key, bool instagram, bool jpeg, string refusal, CancellationToken ct)
    {
        byte[] bytes;
        await using (var stream = await storage.OpenReadAsync(StorageBucket.Public, key, ct))
        {
            if (stream is null) throw new DomainRuleException("marketing_media_invalid", "marketing_media_invalid");
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            if (buffer.Length > MaxBytes) throw new DomainRuleException(refusal, refusal);
            bytes = buffer.ToArray();
        }

        ImageInfo? info;
        using (var probe = new MemoryStream(bytes, writable: false))
            info = ImageInfo.FromStream(probe);
        if (info is not { Width: > 0, Height: > 0 } size) throw new DomainRuleException(refusal, refusal);
        var ratio = (double)size.Width / size.Height;
        if (instagram && jpeg && ratio is >= MinRatio and <= MaxRatio && size.Width <= MaxWidth) return url;

        RasterImage image;
        try
        {
            image = RasterImage.Decode(bytes, MaxPixels);
        }
        catch (InvalidDataException)
        {
            throw new DomainRuleException(refusal, refusal);
        }

        using (image)
        {
            var fitted = instagram ? Fit(image) : image;
            try
            {
                var target = $"orgs/{orgId:D}/marketing/social/{Hash(url)}.jpg";
                if (!await storage.ExistsAsync(StorageBucket.Public, target, ct))
                {
                    using var output = new MemoryStream();
                    new ImageWriter().WriteJpg(fitted.Rgb, fitted.Width, fitted.Height, StbImageWriteSharp.ColorComponents.RedGreenBlue, output, 90);
                    output.Position = 0;
                    await storage.PutAsync(StorageBucket.Public, target, output, "image/jpeg", ct);
                    logger.LogInformation("Social media: JPEG copy {Width}x{Height} of a gallery photo made for the post", fitted.Width, fitted.Height);
                }

                return storage.GetPublicUrl(target);
            }
            finally
            {
                if (!ReferenceEquals(fitted, image)) fitted.Dispose();
            }
        }
    }

    // Centre crop to the nearest ratio Instagram accepts, then at most 1440 px wide.
    private static RasterImage Fit(RasterImage image)
    {
        var ratio = (double)image.Width / image.Height;
        var cropped = ratio switch
        {
            < MinRatio => image.Cropped(0, (image.Height - (int)(image.Width / MinRatio)) / 2, image.Width, (int)(image.Width / MinRatio)),
            > MaxRatio => image.Cropped((image.Width - (int)(image.Height * MaxRatio)) / 2, 0, (int)(image.Height * MaxRatio), image.Height),
            _ => image,
        };
        if (cropped.Width <= MaxWidth) return cropped;
        var resized = cropped.Resized(MaxWidth, Math.Max(1, (int)Math.Round((double)cropped.Height * MaxWidth / cropped.Width)));
        if (!ReferenceEquals(cropped, image)) cropped.Dispose();
        return resized;
    }

    private static string Extension(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() : "";

    private static string Hash(string url) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..32];
}
