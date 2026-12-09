using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Crm;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// CRM guest profiles for the caller's org. <see cref="ICrmProfileReadService"/> decides the scope: a caller sees the profiles that have a
/// booking at a property it reaches or are linked to one without a booking (an imported list, a welcome page), and the figures it sees are
/// computed over those bookings and the imported stays of those properties. A profile or a merge proposal of another org,
/// or one the caller does not reach, is a 404 like a missing one. Behind <c>Features:CrmMarketing</c>: 404 while it is off, before
/// authentication.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[Authorize(Policy = CasazenPolicies.GuestRead)]
public class CrmController(
    ICrmProfileReadService profiles,
    ICrmProfileMergeService merges,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IFeatureFlags featureFlags,
    ILogger<CrmController> logger) : ControllerBase
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = CrmProfileRules.MaxPageSize;
    public const int MaxTagsPerGuest = CrmProfileRules.MaxTags;

    public const string ProfileNotFoundCode = "crm_profile_not_found";

    public const string MergeCandidateNotFoundCode = "crm_merge_candidate_not_found";

    public const int SearchMaxBodyBytes = 4096;

    /// <summary>
    /// The profiles of the caller's org that the caller reaches (see the class), filtered and sorted. A caller with no reach gets
    /// 403 and is never widened to the whole org. Kept only for the web app deployed before <see cref="SearchGuests"/>: the search can be an
    /// e-mail address or a phone number, which a URL must not carry.
    /// </summary>
    /// <param name="search">A part of the name of the guest, or an exact e-mail address or phone number.</param>
    /// <param name="country">The country of the profile.</param>
    /// <param name="language">The language of the profile (<c>it</c>, <c>en</c>).</param>
    /// <param name="channel">The channel the guest booked on: <c>Direct</c>, <c>Airbnb</c>, <c>BookingCom</c>...</param>
    /// <param name="tag">A tag of the profile.</param>
    /// <param name="minStays">At least this many stays.</param>
    /// <param name="reachableByEmail"><c>true</c>: with an e-mail address that may receive marketing; <c>false</c>: without.</param>
    /// <param name="sort"><c>lastStay</c> (default), <c>spend</c>, <c>stays</c> or <c>name</c>.</param>
    /// <param name="page">From 1.</param>
    /// <param name="pageSize">At most 100.</param>
    /// <param name="segmentId">The members of a group (with <c>Features:MarketingAudienceInsights</c>, ignored otherwise).</param>
    /// <param name="audienceReason">With <paramref name="segmentId"/>: the members counted under this reason.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("guests")]
    [ProducesResponseType(typeof(PagedResultDto<CrmProfileListItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<ActionResult<PagedResultDto<CrmProfileListItemDto>>> GetGuests(
        [FromQuery] string? search,
        [FromQuery] string? country,
        [FromQuery] string? language,
        [FromQuery] string? channel,
        [FromQuery] string? tag,
        [FromQuery] int? minStays,
        [FromQuery] bool? reachableByEmail,
        [FromQuery] CrmProfileSort sort = CrmProfileSort.LastStay,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize,
        [FromQuery] Guid? segmentId = null,
        [FromQuery] string? audienceReason = null,
        CancellationToken cancellationToken = default) =>
        ListAsync(
            new CrmProfileFilter(search, country, language, channel, tag, minStays, reachableByEmail, sort, segmentId, audienceReason),
            page,
            pageSize,
            cancellationToken);

    /// <summary>
    /// The same list as <see cref="GetGuests"/>, with the filters in the body: the search can be an e-mail address or a phone number, and a
    /// URL ends up in proxy and access logs.
    /// </summary>
    [HttpPost("guests/search")]
    [RequestSizeLimit(SearchMaxBodyBytes)]
    [ProducesResponseType(typeof(PagedResultDto<CrmProfileListItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<ActionResult<PagedResultDto<CrmProfileListItemDto>>> SearchGuests(
        [FromBody] CrmProfileSearchRequest request,
        CancellationToken cancellationToken = default) =>
        ListAsync(request.ToFilter(), request.Page, request.PageSize, cancellationToken);

    [HttpGet("guests/{id:guid}")]
    [ProducesResponseType(typeof(CrmProfileDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CrmProfileDetailDto>> GetGuest(Guid id, CancellationToken cancellationToken = default)
    {
        if (await ResolveScopeAsync(cancellationToken) is not { } scope)
            return ProfileNotFound();

        var detail = await profiles.GetAsync(scope, id, cancellationToken);
        return Ok(CrmProfileDetailDto.From(detail));
    }

    /// <summary>
    /// Replaces the tags of a profile: at most 50, each 1 to 40 characters, no two alike (422 <c>crm_tags_invalid</c> otherwise). A profile of
    /// another org, or one the caller does not reach, is 404 <c>crm_profile_not_found</c>.
    /// </summary>
    /// <param name="id">The profile.</param>
    /// <param name="request">The tags.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("guests/{id:guid}/tags")]
    [Authorize(Policy = CasazenPolicies.GuestWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetTags(Guid id, [FromBody] SetCrmTagsRequest request, CancellationToken cancellationToken = default)
    {
        if (await ResolveScopeAsync(cancellationToken) is not { } scope)
            return ProfileNotFound();

        await profiles.SetTagsAsync(scope, id, request.Tags, cancellationToken);

        logger.LogInformation("User {UserId} replaced the tags of CRM profile {ProfileId}", User.GetUserId(), id);
        return NoContent();
    }

    /// <summary>
    /// The merge proposals the caller can decide: both profiles reached in full (every guest of each at a property the caller reaches), the surest first, each with the score, the reasons and a
    /// side-by-side summary of the two profiles (the values of the contacts masked). Nothing merges by itself; a person decides.
    /// A caller with no reach gets 403 and is never widened to the whole org.
    /// </summary>
    /// <param name="page">From 1.</param>
    /// <param name="pageSize">At most 100.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("merge-candidates")]
    [ProducesResponseType(typeof(PagedResultDto<CrmMergeCandidateDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PagedResultDto<CrmMergeCandidateDto>>> GetMergeCandidates(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        if (await ResolveScopeAsync(cancellationToken) is not { } scope)
            return Forbid();

        var result = await merges.ListProposedAsync(scope, page, pageSize, cancellationToken);

        return Ok(new PagedResultDto<CrmMergeCandidateDto>
        {
            Items = result.Items.Select(CrmMergeCandidateDto.From).ToList(),
            TotalCount = result.TotalCount,
            Page = result.Page,
            PageSize = result.PageSize,
        });
    }

    /// <summary>
    /// The two profiles are two people: the proposal is dismissed with the time and the user, and the pair is never proposed again.
    /// 404 <c>crm_merge_candidate_not_found</c> (another org's, or a pair with a profile the caller does not reach in full); 409
    /// <c>crm_merge_not_proposed</c> when it was already decided, and nothing changes.
    /// </summary>
    /// <param name="id">The proposal.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("merge-candidates/{id:guid}/dismiss")]
    [Authorize(Policy = CasazenPolicies.GuestWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DismissMergeCandidate(Guid id, CancellationToken cancellationToken = default)
    {
        if (await ResolveScopeAsync(cancellationToken) is not { } scope)
            return MergeCandidateNotFound();

        await merges.DismissAsync(scope, id, User.GetUserId(), cancellationToken);

        logger.LogInformation("User {UserId} dismissed merge proposal {CandidateId}", User.GetUserId(), id);
        return NoContent();
    }

    /// <summary>
    /// The two profiles are one person: the guests and the contacts of the other profile move to the survivor (a contact is never edited: basis,
    /// confirmation and suppression move as they are), the tags are joined, the aggregates are computed again and the other profile stays as a
    /// tombstone. Answers the survivor as the list shows it. 404 <c>crm_merge_candidate_not_found</c>; 409 <c>crm_merge_not_proposed</c> (already
    /// decided, nothing changes); 422 <c>crm_merge_survivor_invalid</c> (the survivor is not one of the two profiles).
    /// </summary>
    /// <param name="id">The proposal.</param>
    /// <param name="request">The profile that stays.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("merge-candidates/{id:guid}/merge")]
    [Authorize(Policy = CasazenPolicies.GuestWrite)]
    [ProducesResponseType(typeof(CrmProfileListItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CrmProfileListItemDto>> MergeProfiles(
        Guid id,
        [FromBody] MergeCrmProfilesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await ResolveScopeAsync(cancellationToken) is not { } scope)
            return MergeCandidateNotFound();

        var survivor = await merges.MergeAsync(scope, id, request.SurvivorProfileId, User.GetUserId(), cancellationToken);

        logger.LogInformation(
            "User {UserId} merged the profiles of merge proposal {CandidateId} into {ProfileId}",
            User.GetUserId(),
            id,
            survivor.Id);
        return Ok(CrmProfileListItemDto.From(survivor));
    }

    private async Task<ActionResult<PagedResultDto<CrmProfileListItemDto>>> ListAsync(
        CrmProfileFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Retrieving CRM guest profiles: search {HasSearch}, sort {Sort}", !string.IsNullOrWhiteSpace(filter.Search), filter.Sort);

        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope is null)
            return Forbid();

        if (!featureFlags.IsEnabled(FeatureFlags.MarketingAudienceInsights))
            filter = filter with { SegmentId = null, AudienceReason = null };
        else if (filter.SegmentId is null)
            filter = filter with { AudienceReason = null };

        var result = await profiles.ListAsync(scope, filter, page, pageSize, cancellationToken);

        return Ok(new PagedResultDto<CrmProfileListItemDto>
        {
            Items = result.Items.Select(CrmProfileListItemDto.From).ToList(),
            TotalCount = result.TotalCount,
            Page = result.Page,
            PageSize = result.PageSize,
        });
    }

    private async Task<HostScope?> ResolveScopeAsync(CancellationToken cancellationToken = default)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        return orgId is null
            ? null
            : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
    }

    private ObjectResult ProfileNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, ProfileNotFoundCode, "CrmProfileNotFound");

    private ObjectResult MergeCandidateNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, MergeCandidateNotFoundCode, "CrmMergeCandidateNotFound");
}
