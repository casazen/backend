using System.ComponentModel.DataAnnotations;

namespace Casazen.Web.Bookings.DTOs;

public sealed class BookingLabelRequest
{
    public string? Name { get; set; }

    public string? Color { get; set; }
}

public sealed class BookingLabelsRequest
{
    [Required(ErrorMessage = "BookingLabelIdsRequired")]
    public List<Guid>? LabelIds { get; set; }
}
