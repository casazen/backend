using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Identity;
using Casazen.Infrastructure.Jobs;

namespace Casazen.Web.Extensions;

// The flags are evaluated at runtime, so the registrations must be available even when a feature starts disabled.
public static class IdentityVerificationServiceCollectionExtensions
{
    public static IServiceCollection AddSelfHostedIdentityVerification(this IServiceCollection services)
    {
        services.AddOptions<IdentityVerificationOptions>()
            .BindConfiguration(IdentityVerificationOptions.SectionName);

        services.AddSingleton<IdentityPolicyProvider>();
        services.AddSingleton<IdentityConfigurationFingerprint>();
        services.AddSingleton<DocumentFormatRegistry>();

        services.AddScoped<IIdentitySegmentService, IdentitySegmentService>();

        services.AddScoped<ICheckInDocumentReader, LocalCheckInDocumentReader>();

        services.AddSingleton<DocumentGeometryInspector>();
        services.AddSingleton<DocumentSideClassifier>();

        services.AddScoped<ZonedFieldReader>();
        services.AddScoped<IZonedFieldReader>(provider => provider.GetRequiredService<ZonedFieldReader>());
        services.AddSingleton<DocumentCoherenceChecker>();

        services.AddScoped<DocumentPictureAnalyzer>();
        services.AddScoped<ZonedPrefillServices>();

        services.AddSingleton<FrameSequenceReader>();
        services.AddSingleton<PresenceChallengeIssuer>();
        services.AddScoped<IIdentityPresenceFlow>(provider => (IIdentityPresenceFlow)provider.GetRequiredService<IIdentityVerificationFlowService>());
        services.AddSingleton<PresenceSequenceValidator>();

        // E72/F01/US02/T01: the choice of the frames (stateless: the draw is RandomNumberGenerator) and the liveness of the frames it chose. The evaluator is scoped because the
        // anti-spoofing service of the check-in is.
        services.AddSingleton<PresenceFrameSelector>();
        services.AddScoped<SequenceLivenessEvaluator>();
        services.AddSingleton<PresenceMatcher>();

        // E72/F01/US02/T03: the comparison of the optional second candidates with the reference models on the same cases, for the offline qualification runner (E74) and nothing else. It is
        // registered so that the runner can ask for it; no service of the flow takes it (a test proves that the verification flow does not depend on it), and with no candidate configured
        // it answers with the reference alone.
        services.AddSingleton<IBiometricCandidateComparison, BiometricCandidateComparison>();

        services.AddSingleton<IdentityDecisionEngine>();
        services.AddScoped<IPresenceEvidenceCollector, PresenceEvidenceCollector>();

        services.AddScoped<IdentityReviewEvidenceStore>();
        services.AddScoped<Casazen.Core.Identity.Contracts.IIdentityVerificationRegister, Casazen.Infrastructure.Identity.Services.IdentityVerificationRegister>();
        services.AddScoped<Casazen.Infrastructure.Identity.Services.IdentityOperatorWorkbench>();
        services.AddScoped<IEventHandler<Casazen.Core.Events.DomainEvent>, Casazen.Infrastructure.Identity.Services.IdentityRegisterAutoApprovals>();
        services.AddScoped<Casazen.Infrastructure.CheckIn.Services.GuestChatDelivery>();
        services.AddScoped<Casazen.Infrastructure.CheckIn.Services.VerifiedAccessCodeDelivery>();
        services.AddScoped<IdentityRetentionService>();
        services.AddSingleton<IdentityRetentionRunLog>();
        services.AddScoped<IdentityEvidencePurgeJob>();

        services.AddScoped<IIdentityVerificationMetricsService, IdentityVerificationMetricsService>();
        services.AddScoped<IdentityPilotExport>();

        return services;
    }
}
