using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public record MarketingMediaView(Guid Id, Guid? PropertyId, string Kind, string Url, string ContentType, int Width, int Height, string? Title,
    string? Credit, string? License, string? SourceUrl, DateTime CreatedAt);

// The brand colour is the one the e-mails use (the org's colour when white text reads on it), so a graphic matches the campaign it goes in.
public record MarketingLibraryView(List<MarketingMediaView> Items, string BrandColor);

// Width and height are those of the original on Commons; ImageUrl is the original, ThumbnailUrl a preview for the grid only.
public record PlacePhotoView(string Title, string ThumbnailUrl, string ImageUrl, int Width, int Height, string Quality, string Credit, string License,
    string SourceUrl);

public static class MarketingMediaKinds
{
    public const string Upload = "upload";
    public const string Promo = "promo";
    public const string Place = "place";
    public const string Event = "event";

    // A place photo comes only from the import, which records its author and licence: an upload cannot claim to be one.
    public static readonly string[] Uploadable = [Upload, Promo, Event];
}

public static class MarketingMediaLimits
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const long MaxRequestBytes = MaxBytes + 64 * 1024;
    public const int MaxSidePixels = 8000;
    public const long MaxPixels = 40_000_000;
    public const int MaxItems = 500;
    public const int MaxTitle = 200;
    public const int MaxQuery = 100;
}

public sealed class MarketingMediaLibrary(AppDbContext db, IFileStorage storage, WikimediaCommonsClient commons, TimeProvider clock,
    ILogger<MarketingMediaLibrary> logger, IFeatureFlags? flags = null)
{
    public bool Enabled => flags?.IsEnabled(FeatureFlags.MarketingMediaLibrary) == true;

    // An image tied to a home is the business of the people who reach that home; one of the whole org is for everyone who does marketing.
    public IQueryable<MarketingMediaItem> Visible(HostScope scope)
    {
        var properties = db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope);
        return db.MarketingMediaItems.Where(m => m.OrgId == scope.OrgId && m.DeletedAt == null &&
            (m.PropertyId == null || properties.Any(p => p.Id == m.PropertyId)));
    }

    public async Task<MarketingLibraryView> ListAsync(HostScope scope, CancellationToken ct)
    {
        var rows = await Visible(scope).AsNoTracking().OrderByDescending(m => m.CreatedAt).Take(MarketingMediaLimits.MaxItems).ToListAsync(ct);
        var color = await db.Orgs.AsNoTracking().Where(o => o.Id == scope.OrgId).Select(o => o.ThemeColor).SingleOrDefaultAsync(ct);
        return new MarketingLibraryView(rows.Select(View).ToList(), Marketing.MarketingEmailLayouts.AccentOf(color));
    }

    public async Task<MarketingMediaView> UploadAsync(HostScope scope, string? kind, byte[] content, Guid? propertyId, string? title, string? userId,
        CancellationToken ct)
    {
        if (kind is null || !MarketingMediaKinds.Uploadable.Contains(kind)) throw Invalid("marketing_media_kind_invalid");
        var item = await StoreAsync(scope, kind, content, propertyId, title, ct);
        item.CreatedBy = userId;
        return await SaveAsync(item, ct);
    }

    public async Task<List<PlacePhotoView>> SearchPlacesAsync(string? query, CancellationToken ct)
    {
        var text = query?.Trim() ?? string.Empty;
        if (text.Length is < 2 or > MarketingMediaLimits.MaxQuery) throw Invalid("marketing_place_query_invalid");
        var photos = await commons.SearchAsync(text, ct);
        return photos.Select(p => new PlacePhotoView(p.Title, p.ThumbnailUrl, p.OriginalUrl, p.Width, p.Height, p.Assessment.ToString().ToLowerInvariant(),
            CreditOf(p), p.License, p.SourceUrl)).ToList();
    }

    // The photo is copied to our storage: a mass e-mail or a post never points at an image of another origin, and a file renamed or
    // deleted on Commons does not break what was already sent.
    public async Task<MarketingMediaView> ImportPlaceAsync(HostScope scope, string? title, Guid? propertyId, string? userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 300) throw Invalid("marketing_place_photo_unavailable");
        var existing = await Visible(scope).AsNoTracking()
            .FirstOrDefaultAsync(m => m.Kind == MarketingMediaKinds.Place && m.Title == title && m.PropertyId == propertyId, ct);
        if (existing is not null) return View(existing);
        var (photo, bytes) = await DownloadPlaceAsync(title, ct);
        var item = await StoreAsync(scope, MarketingMediaKinds.Place, bytes, propertyId, photo.Title, ct);
        item.Credit = Truncate(CreditOf(photo), 300);
        item.License = Truncate(photo.License, 80);
        item.SourceUrl = photo.SourceUrl;
        item.CreatedBy = userId;
        return await SaveAsync(item, ct);
    }

    // The 4K rendition first; a 4K JPEG of Commons can pass the size limit, and then the Full HD one is taken.
    private async Task<(CommonsPhoto Photo, byte[] Bytes)> DownloadPlaceAsync(string title, CancellationToken ct)
    {
        foreach (var width in WikimediaCommonsClient.ImportWidths)
        {
            var photo = await commons.FindAsync(title, width, ct);
            if (photo is null || !CommonsPlacePhotos.IsWanted(photo)) break;
            if (!CommonsPlacePhotos.IsFullHd(CommonsPlacePhotos.RenditionAt(photo, width))) continue;
            if (await commons.DownloadAsync(photo, MarketingMediaLimits.MaxBytes, ct) is { } bytes) return (photo, bytes);
        }
        throw Invalid("marketing_place_photo_unavailable");
    }

    // Removed from the library only: the file stays, because the e-mails already sent and the posts already published show it.
    public async Task DeleteAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var item = await Visible(scope).SingleOrDefaultAsync(m => m.Id == id, ct) ?? throw NotFound();
        item.DeletedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    // The canvas of the graphic editor cannot read an image of another origin: the browser gets the bytes through the API, only of an image
    // the caller may already use (a photo of a home in reach or an image of the library), and only from our own storage.
    public async Task<(Stream Content, string ContentType)> ImageAsync(HostScope scope, string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2000) throw NotFound();
        var item = await Visible(scope).AsNoTracking().Where(m => m.Url == url).Select(m => new { m.StorageKey, m.ContentType }).FirstOrDefaultAsync(ct);
        string? key = item?.StorageKey;
        if (key is null)
        {
            var photos = await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).AsNoTracking().Select(p => p.PhotoUrls).ToListAsync(ct);
            if (!photos.Any(list => list != null && list.Contains(url))) throw NotFound();
            key = storage.TryGetPublicKey(url);
        }
        if (key is null) throw NotFound();
        var stream = await storage.OpenReadAsync(StorageBucket.Public, key, ct) ?? throw NotFound();
        var head = new byte[ImageSignature.HeaderLength];
        var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var type = ImageSignature.Detect(head.AsSpan(0, read));
        if (type is null)
        {
            await stream.DisposeAsync();
            throw NotFound();
        }
        var buffer = new MemoryStream();
        buffer.Write(head, 0, read);
        await stream.CopyToAsync(buffer, ct);
        await stream.DisposeAsync();
        buffer.Position = 0;
        return (buffer, type);
    }

    public async Task<HashSet<string>> UrlsAsync(HostScope scope, CancellationToken ct) =>
        Enabled ? (await Visible(scope).AsNoTracking().Select(m => m.Url).ToListAsync(ct)).ToHashSet() : [];

    // One line per credited image, in the order the content uses them; written by the server so the host cannot drop the attribution.
    internal static async Task<List<string>> CreditsAsync(AppDbContext db, Guid orgId, IReadOnlyCollection<string> urls, CancellationToken ct)
    {
        if (urls.Count == 0) return [];
        var rows = await db.MarketingMediaItems.AsNoTracking()
            .Where(m => m.OrgId == orgId && m.Credit != null && urls.Contains(m.Url))
            .Select(m => new { m.Url, m.Credit, m.License }).ToListAsync(ct);
        var lines = new List<string>();
        foreach (var url in urls)
        {
            if (rows.FirstOrDefault(r => r.Url == url) is { } row && CreditLine(row.Credit!, row.License) is var line && !lines.Contains(line))
                lines.Add(line);
        }
        return lines;
    }

    public static string CreditLine(string credit, string? license) =>
        string.IsNullOrWhiteSpace(license) ? $"📷 {credit}" : $"📷 {credit} · {license}";

    private static string CreditOf(CommonsPhoto photo) =>
        photo.Author.Length > 0 ? $"{photo.Author} / Wikimedia Commons" : "Wikimedia Commons";

    private async Task<MarketingMediaItem> StoreAsync(HostScope scope, string kind, byte[] content, Guid? propertyId, string? title, CancellationToken ct)
    {
        if (propertyId is { } id && !await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).AnyAsync(p => p.Id == id, ct))
            throw Invalid("property_not_found");
        if (content.Length == 0) throw Invalid("marketing_media_file_invalid");
        if (content.Length > MarketingMediaLimits.MaxBytes) throw Invalid("marketing_media_too_large");
        // JPEG and PNG only: every channel takes them, while Instagram and many mail clients refuse WebP.
        var type = ImageSignature.Detect(content.AsSpan(0, Math.Min(content.Length, ImageSignature.HeaderLength)));
        if (type is not ("image/jpeg" or "image/png")) throw Invalid("marketing_media_file_invalid");
        var clean = ShowcaseImageSanitizer.Clean(content, type) ?? throw Invalid("marketing_media_file_invalid");
        (int Width, int Height)? measured;
        await using (var stream = new MemoryStream(clean, writable: false))
            measured = await ImageSizeReader.ReadAsync(stream, ct);
        if (measured is not { } size) throw Invalid("marketing_media_file_invalid");
        if (size.Width > MarketingMediaLimits.MaxSidePixels || size.Height > MarketingMediaLimits.MaxSidePixels ||
            (long)size.Width * size.Height > MarketingMediaLimits.MaxPixels)
            throw Invalid("marketing_media_too_large");
        if (await db.MarketingMediaItems.CountAsync(m => m.OrgId == scope.OrgId && m.DeletedAt == null, ct) >= MarketingMediaLimits.MaxItems)
            throw Invalid("marketing_media_limit");

        var item = new MarketingMediaItem
        {
            OrgId = scope.OrgId,
            PropertyId = propertyId,
            Kind = kind,
            ContentType = type,
            Width = size.Width,
            Height = size.Height,
            Bytes = clean.Length,
            Title = string.IsNullOrWhiteSpace(title) ? null : Truncate(title.Trim(), MarketingMediaLimits.MaxTitle),
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        item.StorageKey = StorageKeys.MarketingMedia(scope.OrgId, $"{kind}-{item.Id:N}{(type == "image/png" ? ".png" : ".jpg")}");
        await using (var stored = new MemoryStream(clean, writable: false))
            await storage.PutAsync(StorageBucket.Public, item.StorageKey, stored, type, ct);
        item.Url = storage.GetPublicUrl(item.StorageKey);
        return item;
    }

    private async Task<MarketingMediaView> SaveAsync(MarketingMediaItem item, CancellationToken ct)
    {
        try
        {
            db.MarketingMediaItems.Add(item);
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            try
            {
                await storage.DeleteAsync(StorageBucket.Public, item.StorageKey, CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not remove the object of a marketing image that was not added. OrgId={OrgId}", item.OrgId);
            }
            throw;
        }
        logger.LogInformation("Org {OrgId}: marketing image stored (kind {Kind}, {Bytes} bytes)", item.OrgId, item.Kind, item.Bytes);
        return View(item);
    }

    private static MarketingMediaView View(MarketingMediaItem m) =>
        new(m.Id, m.PropertyId, m.Kind, m.Url, m.ContentType, m.Width, m.Height, m.Title, m.Credit, m.License, m.SourceUrl, m.CreatedAt);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max].TrimEnd();

    private static DomainRuleException Invalid(string code) => new(code, code);

    private static NotFoundException NotFound() =>
        new("marketing media not found") { Code = "marketing_media_not_found", MessageKey = "marketing_media_not_found" };
}
