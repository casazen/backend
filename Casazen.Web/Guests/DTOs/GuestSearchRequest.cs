using Casazen.Web.Controllers;

namespace Casazen.Web.DTOs;

/// <summary>
/// The search of the guest registry, in the body: the text is matched against the e-mail and the phone too, so it can be personal data that
/// must never be in a URL (proxy and access logs, browser history).
/// </summary>
public class GuestSearchRequest
{
    public string? Search { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = GuestsController.DefaultPageSize;
}
