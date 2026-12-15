using Casazen.Infrastructure.GuestPortal;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.BackgroundJobs;
using Casazen.Web.Infrastructure;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/properties/{propertyId:guid}/guest-house-guide")]
[Authorize(Policy = CasazenPolicies.GuestPortalManage)]
[FeatureGate(FeatureFlags.GuestPortal)]
[PrivateAnswer]
public sealed class GuestHouseGuideController(
    AppDbContext db, IHostResourceLookup resources, IAuthorizationService authorization, GuestHouseGuideStorage guides,
    GuestGuideFiles files, IFeatureFlags flags, IBackgroundJobClient jobs, ILogger<GuestHouseGuideController> logger) : ControllerBase
{
    private bool RichContent => flags.IsEnabled(FeatureFlags.GuestGuideMedia);

    [HttpGet]
    public async Task<IActionResult> Get(Guid propertyId, CancellationToken ct)
    {
        var properties = await EditableAsync(propertyId, ct);
        if (properties is null)
            return NotFound();
        var json = await properties.Select(p => p.GuestHouseGuideJson).SingleAsync(ct);
        return Ok(guides.Read(propertyId, json).ForEditor(RichContent));
    }

    [HttpGet("media/{id:guid}")]
    [FeatureGate(FeatureFlags.GuestGuideMedia)]
    public async Task<IActionResult> Media(Guid propertyId, Guid id, CancellationToken ct)
    {
        var properties = await EditableAsync(propertyId, ct);
        if (properties is null)
            return NotFound();
        var json = await properties.Select(p => p.GuestHouseGuideJson).SingleAsync(ct);
        return await files.ReadAsync(propertyId, guides.Read(propertyId, json), id, ct, allowRedirect: false);
    }

    [HttpPut]
    [RequestSizeLimit(262_144)]
    public Task<IActionResult> Put(Guid propertyId, GuestHouseGuide guide, CancellationToken ct) =>
        SaveAsync(propertyId, guide, null, ct);

    [HttpPut("content")]
    [FeatureGate(FeatureFlags.GuestGuideMedia)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(GuestGuideFiles.MaxRequestBytes)]
    [RequestFormLimits(ValueLengthLimit = 262_144, MultipartBodyLengthLimit = GuestGuideFiles.MaxRequestBytes)]
    public async Task<IActionResult> PutContent(Guid propertyId, [FromForm] string document, CancellationToken ct)
    {
        GuestHouseGuide? guide;
        try
        {
            guide = JsonSerializer.Deserialize<GuestHouseGuide>(document, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return BadRequest();
        }
        if (guide?.Content is null || string.IsNullOrEmpty(guide.EditVersion) || !TryValidateModel(guide))
            return BadRequest();
        return await SaveAsync(propertyId, guide, Request.Form.Files, ct);
    }

    private async Task<IActionResult> SaveAsync(Guid propertyId, GuestHouseGuide guide, IFormFileCollection? incoming, CancellationToken ct)
    {
        var properties = await EditableAsync(propertyId, ct);
        if (properties is null)
            return NotFound();
        var row = await properties.Select(p => new { p.OrgId, p.GuestHouseGuideJson }).SingleAsync(ct);
        var previous = guides.Read(propertyId, row.GuestHouseGuideJson);
        if (guide.EditVersion is not null && guide.EditVersion != previous.ForEditor(true).EditVersion)
            return Conflict();

        // Legacy text-only editors cannot remove attachments by omitting them.
        var content = incoming is null ? previous.ContentAfterPlainTextEdit(guide) : previous.Content;
        var uploads = new Dictionary<Guid, IFormFile>();
        if (incoming is not null)
        {
            content = await files.PrepareAsync(guide.Content!, content ?? GuestGuideContent.Empty, incoming, uploads, ct);
            if (content is null)
                return BadRequest();
        }

        var next = guide with { Content = content, Translations = null, EditVersion = null };
        var json = guides.Protect(propertyId, next);
        // The new document becomes visible only after every referenced object is durable.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await properties.Where(p => p.GuestHouseGuideJson == row.GuestHouseGuideJson)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.GuestHouseGuideJson, json), ct);
        if (changed == 0)
            return Conflict();

        var added = new List<Guid>();
        try
        {
            foreach (var media in content?.Media ?? [])
            {
                if (uploads.TryGetValue(media.Id, out var upload))
                {
                    added.Add(media.Id);
                    await files.StoreAsync(propertyId, media, upload, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            await files.DeleteAsync(propertyId, added);
            throw;
        }

        // Once storage is ready, a browser disconnect must not interrupt acknowledgement of the DB commit.
        await transaction.CommitAsync(CancellationToken.None);
        if (incoming is not null && previous.Content is not null)
            await files.DeleteAsync(propertyId, previous.Content.Media.Select(m => m.Id).Except(content!.Media.Select(m => m.Id)));
        QueueTranslation(row.OrgId, propertyId);
        return incoming is null ? NoContent() : Ok(next.ForEditor(true));
    }

    private async Task<IQueryable<Property>?> EditableAsync(Guid propertyId, CancellationToken ct)
    {
        var scope = await resources.ForPropertyAsync(propertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return null;
        return db.Properties.Where(p => p.Id == propertyId && p.OrgId == scope.OrgId);
    }

    private void QueueTranslation(Guid orgId, Guid propertyId)
    {
        try
        {
            jobs.Enqueue<GuestGuideTranslationJob>(job => job.ExecuteAsync(orgId, propertyId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not queue the translation of the guest guide of property {PropertyId}", propertyId);
        }
    }
}
