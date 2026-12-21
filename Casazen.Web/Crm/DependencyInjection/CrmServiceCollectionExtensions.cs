using Casazen.Core.GuestPortal;
using Casazen.Core.Events;
using Casazen.Core.Marketing;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Octorate;
using Casazen.Infrastructure.Services;
using Casazen.Web.Resources;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Extensions;

/// <summary>
/// The one place where the marketing module (CRM, consents, suppression, campaigns) is registered. Every part of the module adds
/// its registrations here, none in <c>ServiceCollectionExtensions</c>; <c>Program.cs</c> calls it once. Nothing here is conditional: what
/// is not ready yet sits behind <c>Features:CrmMarketing</c> where it is used (the controllers), not by being left out of DI, so the
/// services the always-on paths need (the keyed index, the suppression list) are there whatever the flag says.
/// </summary>
public static class CrmServiceCollectionExtensions
{
    public static IServiceCollection AddCrmMarketing(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<CrmOptions>()
            .BindConfiguration(CrmOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<CrmOptions>, CrmOptionsValidator>();

        services.AddSingleton<ICrmContactIndex, CrmContactIndex>();
        services.AddScoped<MarketingGuestImport>();
        services.AddScoped<ImportedContactConfirmationService>();
        services.AddScoped<ImportedContactConfirmationJob>();
        services.AddScoped<MarketingGuestCategoryService>();
        services.AddSingleton<IMarketingSegmentNames, ResxMarketingSegmentNames>();
        services.AddScoped<MarketingSystemSegmentService>();
        services.AddScoped<IMarketingAudienceBreakdown, MarketingAudienceReasonBreakdown>();
        services.AddScoped<MarketingGroupConfirmationService>();
        services.AddScoped<MarketingGroupConfirmationJob>();

        // The matching of a guest to a CRM profile; the one writer of the contacts, with the rules of who may be written to (CrmContactRules); and the sync that keeps both in
        // step with the bookings of every source. The sync does nothing unless Features:CrmMarketing is on and the key of the index is set
        // (ICrmProfileSyncService.IsAvailable, CrmProfileSyncGate): it copies contact data into tables the erasure does not reach yet.
        services.AddScoped<IGuestMatchingService, GuestMatchingService>();
        services.AddScoped<ICrmContactService, CrmContactService>();
        services.AddScoped<ICrmProfileSyncService, CrmProfileSyncService>();

        services.AddScoped<IEventHandler<DomainEvent>, CrmBookingEventHandler>();
        services.AddScoped<CrmProfileSyncJob>();
        services.AddScoped<CrmProfileReconciler>();
        services.AddScoped<CrmProfileReconcileJob>();

        // The contact of the guest of ONE Octorate booking, read when someone needs it and stored as contacts of
        // the CRM. Registered whatever the flags say; it reads nothing unless Crm:OctorateContactsEnabled (and the connector) is on, which the
        // product owner turns on once the static IP addresses are registered with Octorate. The ledger is the memory of the cap per hour and of
        // the bookings read or refused (one for the application, in memory); the handler only shortens the wait after a booking is imported.
        services.AddSingleton<OctorateContactReadLedger>();
        services.AddScoped<IOctorateContactsService, OctorateContactsService>();
        services.AddScoped<IEventHandler<DomainEvent>, OctorateContactsEventHandler>();

        // The collection of the marketing consents. The double opt-in: the signed link of the confirmation e-mail
        // (the secret of the signed links, no address in it) and the service that sends the e-mail and records the click. Not behind
        // Features:CrmMarketing: a link already sent keeps working, and every collection point calls it.
        services.AddSingleton<MarketingConfirmationLinks>();
        services.AddScoped<IMarketingConfirmationService, MarketingConfirmationService>();

        services.AddScoped<IPropertyWelcomeLinkService, PropertyWelcomeLinkService>();
        services.AddScoped<IWelcomeConsentService, WelcomeConsentService>();

        services.AddScoped<GuestMarketingPreferencesService>();
        services.AddScoped<IGuestMarketingPreferencesService>(sp => sp.GetRequiredService<GuestMarketingPreferencesService>());
        services.AddScoped<IPortalMarketingPreferences>(sp => sp.GetRequiredService<GuestMarketingPreferencesService>());

        services.AddScoped<ICrmProfileReadService, CrmProfileReadService>();
        services.AddScoped<Casazen.Core.Crm.Contracts.IGuestSegmentMembership, Casazen.Infrastructure.Crm.Services.GuestSegmentMembership>();

        services.AddScoped<ICrmProfileMergeService, CrmProfileMergeService>();

        return services;
    }
}
