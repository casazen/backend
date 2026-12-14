using System.ComponentModel.DataAnnotations;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Entities;

// An image of the org's own for the studio, kept in our public storage: the studio accepts these besides the photos of the properties, never an
// arbitrary address, because a foreign image in a mass e-mail tells its owner who opens it.
[Index(nameof(OrgId), nameof(CreatedAt))]
public class MarketingMediaItem : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid? PropertyId { get; set; }
    // upload, promo, place or event.
    [MaxLength(20)] public string Kind { get; set; } = string.Empty;
    [MaxLength(2000)] public string Url { get; set; } = string.Empty;
    [MaxLength(500)] public string StorageKey { get; set; } = string.Empty;
    [MaxLength(40)] public string ContentType { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Bytes { get; set; }
    [MaxLength(200)] public string? Title { get; set; }
    // The author and the licence of a photo taken from a free source: printed with the image wherever it is used.
    [MaxLength(300)] public string? Credit { get; set; }
    [MaxLength(80)] public string? License { get; set; }
    [MaxLength(2000)] public string? SourceUrl { get; set; }
    [MaxLength(128)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}
