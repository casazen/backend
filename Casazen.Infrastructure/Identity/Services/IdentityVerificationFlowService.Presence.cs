using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Identity;
using Casazen.Core.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The presence challenge of the self-hosted flow (E72/F01/US01/T01, NF-192, ADR-013-R17, decision D6): the part of <see cref="IdentityVerificationFlowService"/> that
/// implements <see cref="IIdentityPresenceFlow"/>. It follows the pattern of the pose challenge of the legacy flow (<c>IssueSelfieChallengeAsync</c>): the challenge is stored
/// in <c>DocumentCheckJson</c> under the same row lock, and the guest receives a proof made with Data Protection that is bound to the session, the token of its link, the
/// attempt, the time of the consent and the challenge. Every call replaces the stored one, so a proof that was received earlier stops working.
/// </summary>
public sealed partial class IdentityVerificationFlowService : IIdentityPresenceFlow
{
    internal const string PresenceTokenPurpose = "Casazen.CheckIn.Presence.v1";

    private const int MaxPresenceTokenLength = 2048;

    public Task<PresenceChallengeIssue?> IssuePresenceChallengeAsync(GuestCheckInSession session, CancellationToken ct) =>
        IssuePresenceChallengeAsync(session, guided: false, ct);

    public Task<PresenceChallengeIssue?> IssueGuidedPresenceChallengeAsync(GuestCheckInSession session, CancellationToken ct) =>
        IssuePresenceChallengeAsync(session, guided: true, ct);

    private Task<PresenceChallengeIssue?> IssuePresenceChallengeAsync(GuestCheckInSession session, bool guided, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);

        var snapshot = identityPolicy?.Snapshot;
        var options = identityOptions?.Value;
        if (!SelfHostedOn || presenceIssuer is null || options is null || snapshot is null || !snapshot.IsReady || biometricModels is not { IsAvailable: true })
            return Task.FromResult<PresenceChallengeIssue?>(null);

        // The section IdentityVerification is valid as a whole or it is not available (IdentityVerificationOptions.Validate): a limit out of its range, a blank path or a hash
        // that is not one means that the numbers announced to the page and applied to its frames are not those of the plan, so, like a missing policy or model, no challenge is
        // issued and the page offers the assisted path. Validate names the setting and its bounds, never its value, and so does the log.
        var invalid = options.Validate();
        if (invalid.Count > 0)
        {
            logger.LogWarning("The presence challenge is not available: the section IdentityVerification is invalid ({Problem})", invalid[0]);
            return Task.FromResult<PresenceChallengeIssue?>(null);
        }

        var policy = snapshot.Policy;
        var limits = options.Presence;
        return WithLockedPoseSessionAsync<PresenceChallengeIssue?>(session, null, async () =>
        {
            // Opened and not closed, and the guest did not choose a person (the assisted path is never handed an automatic challenge); then what the legacy step
            // also asks of a selfie: the consent is the current one, the document step is complete, the verification is not with a person (a refusal, a minor, an
            // organization that does not offer it, the attempts used) and has not passed.
            if (session.IdentityOpenedAt is null || session.IdentityClosedAt is not null || session.IdentityChoice == IdentityChoices.Assisted)
                return null;

            var state = await GetStateAsync(session, ct);
            if (state.Step is not (IdentityVerificationSteps.Selfie or IdentityVerificationSteps.Presence) || ReadCheck(session) is not { } check)
                return null;

            var now = clock.GetUtcNow();
            var attempt = PresenceAttempt(session);
            var challenge = presenceIssuer.Issue(policy, attempt, now, guided);
            var capture = challenge.RulesFor(policy.Presence);
            session.DocumentCheckJson = JsonSerializer.Serialize(check with { Presence = challenge }, Json);
            await db.SaveChangesAsync(ct);

            var proof = PresenceProtector(session, attempt, challenge.Id).Protect(challenge.Id.ToString("N"));
            logger.LogInformation("Presence challenge of session {SessionId} issued for attempt {Attempt}", session.Id, attempt);
            return new PresenceChallengeIssue(
                proof,
                challenge.Steps,
                capture.Challenge.StepMs,
                capture.Challenge.LeadInMs,
                challenge.ExpiresAt,
                capture.Sequence.TargetFps,
                Math.Min(capture.Sequence.MaxFrames, limits.MaxFrames),
                guided ? Math.Min(720, limits.MaxFrameSide) : limits.MaxFrameSide,
                challenge.Guided,
                guided ? capture.Pose.TurnMinYawDegrees : 0,
                guided ? capture.Pose.NeutralMaxDegrees : 0);
        }, ct);
    }

    public bool TryValidatePresenceToken(GuestCheckInSession session, string? challengeToken, out PresenceTokenStatus status, bool guidedOnly = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        status = PresenceTokenStatus.Required;
        if (challengeToken is not { Length: > 0 and <= MaxPresenceTokenLength } || session.BiometricConsentAt is null)
            return false;

        if (ReadCheck(session)?.Presence is not { } challenge || challenge.Attempt != PresenceAttempt(session) || (guidedOnly && !challenge.Guided))
            return false;

        try
        {
            if (!string.Equals(PresenceProtector(session, challenge.Attempt, challenge.Id).Unprotect(challengeToken), challenge.Id.ToString("N"), StringComparison.Ordinal))
                return false;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }

        if (challenge.ExpiresAt <= clock.GetUtcNow())
        {
            status = PresenceTokenStatus.Expired;
            return false;
        }

        status = PresenceTokenStatus.Valid;
        return true;
    }

    /// <summary>The attempt a presence challenge is for: the attempts made, the guided retries used, and this one.</summary>
    private static int PresenceAttempt(GuestCheckInSession session) => session.BiometricAttempts + session.IdentityGuidedRetries + 1;

    private IDataProtector PresenceProtector(GuestCheckInSession session, int attempt, Guid challengeId) =>
        dataProtection.CreateProtector(PresenceTokenPurpose, session.Id.ToString("N"), session.TokenHash, attempt.ToString(CultureInfo.InvariantCulture),
            session.BiometricConsentAt!.Value.Ticks.ToString(CultureInfo.InvariantCulture), challengeId.ToString("N"));
}
