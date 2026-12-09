using Casazen.Core.Services;
using Casazen.Web.Controllers;

namespace Casazen.Web.DTOs.Crm;

/// <summary>
/// The filters of the list of the CRM profiles, in the body: the search can be an e-mail address or a phone number, which must never be in a
/// URL (proxy and access logs, browser history). A search longer than the service reads is cut there, as it always was, never refused.
/// </summary>
public class CrmProfileSearchRequest
{
    public string? Search { get; set; }

    public string? Country { get; set; }

    public string? Language { get; set; }

    public string? Channel { get; set; }

    public string? Tag { get; set; }

    public int? MinStays { get; set; }

    public bool? ReachableByEmail { get; set; }

    public CrmProfileSort Sort { get; set; } = CrmProfileSort.LastStay;

    public Guid? SegmentId { get; set; }

    public string? AudienceReason { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = CrmController.DefaultPageSize;

    public CrmProfileFilter ToFilter() =>
        new(Search, Country, Language, Channel, Tag, MinStays, ReachableByEmail, Sort, SegmentId, AudienceReason);
}
