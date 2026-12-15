using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

public sealed class OnboardingChannelAccessHandoff(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope orgScope,
    IOptions<OctorateOptions> options,
    TimeProvider timeProvider,
    ILogger<OnboardingChannelAccessHandoff> logger,
    IHostEnvironment host) : IChannelAccessHandoff
{
    public const string PortalPagePath = "user/channelmanager/edit.xhtml";

    private readonly OctorateEnvironment _environment = OctorateEnvironments.Of(host);

    public async Task<ChannelAccessHandoffStart> StartAsync(
        Guid orgId,
        string channelCode,
        ChannelAccessResumePoint resume,
        CancellationToken ct)
    {
        var code = CheckedChannel(channelCode);
        var panel = PanelUrlOf(options.Value.FrontendBaseUrl, code)
            ?? throw new DomainConflictException("octorate_panel_url_missing", "OctoratePanelUrlMissing");
        var channel = await ChannelAsync(orgId, resume.BatchId, code, ct) ?? throw VerificationRequired();

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OctorateInventoryImport, $"access:{channel.Id:N}"));
        await db.Entry(channel).ReloadAsync(ct);
        if (channel.PanelStepId != channel.Id || channel.AccessStartedAt is null)
        {
            channel.PanelStepId = channel.Id;
            channel.AccessStartedAt = Now();
            channel.AccessState = ChannelAccessState.Waiting;
            channel.AccessConfirmedByUserId = null;
            channel.AccessCompletedAt = null;
            channel.UpdatedAt = Now();
            await db.SaveChangesAsync(ct);
        }

        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return new ChannelAccessHandoffStart(channel.Id, PanelHandoffMode.ManagedWindow, panel);
    }

    public async Task<ChannelAccessSnapshot> GetAsync(Guid orgId, Guid batchId, string channelCode, bool verifyIfDue, CancellationToken ct)
    {
        var channel = await ChannelAsync(orgId, batchId, CheckedChannel(channelCode), ct);
        if (channel is null || (channel.AccessStartedAt is null && channel.PanelStepId is null))
            return new ChannelAccessSnapshot(null, ChannelAccessState.NotStarted);

        if (verifyIfDue)
            return await VerifyAsync(channel, force: false, ct);

        return Snapshot(channel);
    }

    public async Task ConfirmAsync(Guid orgId, Guid batchId, string userId, string channelCode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var channel = await ChannelAsync(orgId, batchId, CheckedChannel(channelCode), ct) ?? throw VerificationRequired();
        if (Snapshot(channel).IsComplete)
            return;
        if (channel.AccessState != ChannelAccessState.NeedsConfirmation
            || await db.OnboardingPanelSteps.AnyAsync(s => s.OrgId == orgId && s.Kind == PanelStepKind.ChannelAccess
                && s.PropertyId == null && s.ChannelCode == channel.ChannelCode && s.Status == PanelStepStatus.AssistRequested
                && (s.ResumeDraftEntityId == null || s.ResumeDraftEntityId == batchId), ct))
            throw VerificationRequired();

        var verified = await VerifyAsync(channel, force: true, ct);
        if (!verified.IsComplete)
            throw new DomainConflictException("panel_step_not_valid", "ChannelAccessNotValid");
    }

    private async Task<ChannelAccessSnapshot> VerifyAsync(OctorateInventoryImportChannel channel, bool force, CancellationToken ct)
    {
        await using var handle = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
            db, PostgresAdvisoryLocks.Scope.OctorateInventoryImport, $"access:{channel.Id:N}", ct);
        if (handle is null)
            return Snapshot(channel);

        await db.Entry(channel).ReloadAsync(ct);
        var snapshot = Snapshot(channel);
        if (snapshot.IsComplete)
            return snapshot;

        var now = Now();
        var started = channel.AccessStartedAt ?? now;
        var settings = options.Value.ExistingInventory;
        var deadline = started;
        var interval = settings.BackoffAfter(1);
        for (var attempt = 1; attempt <= settings.EffectiveAccessCheckMaxAttempts; attempt++)
        {
            var delay = settings.BackoffAfter(attempt);
            if (deadline <= channel.UpdatedAt)
                interval = delay;

            deadline += delay;
        }
        if (!force && channel.PanelStepId == channel.Id && now < channel.UpdatedAt + interval)
            return snapshot;

        var batch = await db.OctorateInventoryImportBatches.AsNoTracking()
            .SingleAsync(b => b.OrgId == channel.OrgId && b.Id == channel.BatchId, ct);
        var accommodationIds = await ExistingInventoryImportService.ConfirmedAccommodationsAsync(
            db, channel.OrgId, ExistingInventoryImportService.ScopeIds(batch), _environment, ct);
        var state = now >= deadline ? ChannelAccessState.NeedsConfirmation : ChannelAccessState.Verifying;
        using (orgScope.Use(channel.OrgId))
        {
            foreach (var id in accommodationIds)
            {
                try
                {
                    var connections = await client.ListConnectionsAsync(id, ct);
                    if (connections.Any(c => c.PortalCode == channel.ChannelCode && c.IsConnected))
                    {
                        state = ChannelAccessState.Verified;
                        break;
                    }
                }
                catch (OctorateException ex)
                {
                    logger.LogWarning("Octorate access check for batch {BatchId}, channel {ChannelCode} failed ({Code})",
                        channel.BatchId, channel.ChannelCode, ex.Code);
                    if (ex is OctorateRateLimitException)
                        break;
                }
            }
        }

        channel.AccessStartedAt = started;
        channel.PanelStepId = channel.Id;
        channel.AccessState = state;
        channel.AccessConfirmedByUserId = null;
        channel.AccessCompletedAt = state == ChannelAccessState.Verified ? now : null;
        channel.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return Snapshot(channel);
    }

    // Before scoped checks the stored id pointed to a panel step shared by every batch of the organization.
    private static ChannelAccessSnapshot Snapshot(OctorateInventoryImportChannel channel) =>
        channel.PanelStepId == channel.Id && channel.AccessState != ChannelAccessState.Confirmed
            && (channel.AccessState != ChannelAccessState.Verified || channel.AccessCompletedAt != null)
            ? new(channel.Id, channel.AccessState)
            : new(null, ChannelAccessState.Waiting);

    private Task<OctorateInventoryImportChannel?> ChannelAsync(Guid orgId, Guid batchId, string code, CancellationToken ct) =>
        db.OctorateInventoryImportChannels.SingleOrDefaultAsync(
            c => c.OrgId == orgId && c.BatchId == batchId && c.ChannelCode == code, ct);

    private static DomainConflictException VerificationRequired() =>
        new("panel_step_verification_required", "ChannelAccessVerificationRequired");

    /// <summary>
    /// The address of the panel from the configured base: absolute https for a named host, no credentials, no query, no fragment, the default
    /// port and no space, backslash or control character; otherwise <c>null</c>. What is returned is the parse the address is built from.
    /// </summary>
    internal static string? ParsePanelUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();
        foreach (var c in text)
        {
            if (c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c))
                return null;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return null;

        return uri.Scheme == Uri.UriSchemeHttps
               && uri.HostNameType == UriHostNameType.Dns
               && string.IsNullOrEmpty(uri.UserInfo)
               && string.IsNullOrEmpty(uri.Query)
               && string.IsNullOrEmpty(uri.Fragment)
               && uri.IsDefaultPort
            ? uri.AbsoluteUri
            : null;
    }

    /// <summary>
    /// The address a person is sent to for the access to a channel: the page of the connection of that portal on the panel
    /// (<c>{base}/<see cref="PortalPagePath"/>?portal={code}</c>, joined with one slash whatever the base ends with) when the channel code is a number
    /// the channel manager knows the portal by (<see cref="MarketplaceCardRules.IsNumericPortalCode"/>); otherwise the configured base as it is. A
    /// step of another kind has no channel code and gets the base. <c>null</c> when the base is not a valid address of the panel
    /// (<see cref="ParsePanelUrl"/>). The portal code is the only thing added: no organization, property or person data.
    /// </summary>
    internal static string? PanelUrlOf(string? baseUrl, string? channelCode)
    {
        var panel = ParsePanelUrl(baseUrl);
        var code = channelCode?.Trim();
        if (panel is null || !MarketplaceCardRules.IsNumericPortalCode(code))
            return panel;

        return $"{panel.TrimEnd('/')}/{PortalPagePath}?portal={code}";
    }

    private static string CheckedChannel(string channelCode)
    {
        var code = channelCode?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > OnboardingPanelStep.ChannelCodeMaxLength)
            throw new ArgumentException($"A channel code has 1 to {OnboardingPanelStep.ChannelCodeMaxLength} characters.", nameof(channelCode));

        return code;
    }

    private DateTime Now() => timeProvider.GetUtcNow().UtcDateTime;
}
