using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Bookings.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Bookings.Entities;

[Table("BookingNotes")]
public class BookingNote : ITenantOwned
{
    public const int TextMaxLength = 2000;

    public const int AuthorNameMaxLength = 120;

    public const int AuthorUserIdMaxLength = 255;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid BookingId { get; set; }
    public virtual Booking Booking { get; set; } = null!;

    public BookingNoteAudience Audience { get; set; }

    [Required]
    [MaxLength(TextMaxLength)]
    public string Text { get; set; } = string.Empty;

    [Required]
    [MaxLength(AuthorUserIdMaxLength)]
    public string AuthorUserId { get; set; } = string.Empty;

    [MaxLength(AuthorNameMaxLength)]
    public string AuthorName { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
