using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Web.Properties.Support;

namespace Casazen.Web.Extensions;

public static class PropertyServiceCollectionExtensions
{
    public static IServiceCollection AddCasazenPropertyServices(this IServiceCollection services)
    {
        services.AddScoped<PropertyAccess>();
        services.AddScoped<IOtaIntegrationService, OtaIntegrationService>();
        services.AddScoped<IPropertyDocumentService, PropertyDocumentService>();
        services.AddScoped<IPropertyPhotoService, PropertyPhotoService>();
        services.AddScoped<IPropertySiteProfileService, PropertySiteProfileService>();
        services.AddScoped<IPropertyPhotoAltService, PropertyPhotoAltService>();
        services.AddScoped<IPropertyFloorPlanService, PropertyFloorPlanService>();
        services.AddScoped<IPropertyPoiService, PropertyPoiService>();
        services.AddScoped<IPropertyRoomService, PropertyRoomService>();
        services.AddScoped<Casazen.Core.Properties.Contracts.IPropertyGroupService, Casazen.Infrastructure.Properties.Services.PropertyGroupService>();
        services.AddScoped<Casazen.Core.Properties.Contracts.IPropertyCompletenessService, Casazen.Infrastructure.Properties.Services.PropertyCompletenessService>();
        services.AddScoped<Casazen.Core.Properties.Contracts.IPropertySheetActionsService, Casazen.Infrastructure.Properties.Services.PropertySheetActionsService>();
        services.AddScoped<Casazen.Core.Properties.Contracts.IPropertyAccessFieldService, Casazen.Infrastructure.Properties.Services.PropertyAccessFieldService>();
        services.AddScoped<Casazen.Infrastructure.Properties.Services.AccessFieldTemplateFields>();
        services.AddScoped<Casazen.Core.Bookings.Contracts.IBookingSpecialRequestService, Casazen.Infrastructure.Bookings.Services.BookingSpecialRequestService>();
        services.AddScoped<Casazen.Core.Bookings.Contracts.IBookingNoteService, Casazen.Infrastructure.Bookings.Services.BookingNoteService>();
        services.AddScoped<Casazen.Core.Bookings.Contracts.IBookingChargeService, Casazen.Infrastructure.Bookings.Services.BookingChargeService>();
        services.AddScoped<Casazen.Core.Bookings.Contracts.IBookingWorkspaceService, Casazen.Infrastructure.Bookings.Services.BookingWorkspaceService>();
        services.AddScoped<Casazen.Core.Bookings.Contracts.IBookingGuestSlotService, Casazen.Infrastructure.Bookings.Services.BookingGuestSlotService>();
        services.AddScoped<Casazen.Core.Bookings.Contracts.IBookingMoveService, Casazen.Infrastructure.Bookings.Services.BookingMoveService>();
        services.AddScoped<Casazen.Core.Bookings.Contracts.IBookingLabelService, Casazen.Infrastructure.Bookings.Services.BookingLabelService>();
        services.AddScoped<Casazen.Core.Properties.Contracts.IPropertyStartingValuesService, Casazen.Infrastructure.Properties.Services.PropertyStartingValuesService>();
        services.AddScoped<Casazen.Core.Properties.Contracts.IPropertyBulkSettingsService, Casazen.Infrastructure.Properties.Services.PropertyBulkSettingsService>();
        services.AddScoped<IStayDiscountService, StayDiscountService>();
        services.AddScoped<IPropertyListingTextService, PropertyListingTextService>();
        services.AddScoped<PropertyTextDrafts>();
        services.AddScoped<IApeDocumentInspector, ApeDocumentInspector>();
        services.AddScoped<IApeComplianceService, ApeComplianceService>();
        services.AddOptions<Casazen.Core.Options.ApeRegistryOptions>()
            .BindConfiguration(Casazen.Core.Options.ApeRegistryOptions.SectionName);
        services.AddHttpClient<IApeRegistryLookup, Casazen.Infrastructure.External.CenedApeRegistry>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CasaZen-ape-register/1.0");
        });
        services.AddOptions<WhatsAppOptions>().BindConfiguration(WhatsAppOptions.SectionName);
        services.AddHttpClient<IWhatsAppSender, WhatsAppCloudSender>(client =>
        {
            client.BaseAddress = new Uri("https://graph.facebook.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<IPropertyAuthorizationService, PropertyAuthorizationService>();
        services.AddScoped<IHostResourceLookup, HostResourceLookup>();
        services.AddScoped<IAdminAccessAuditService, AdminAccessAuditService>();
        services.AddScoped<IConcordatoFacileAdminService, ConcordatoFacileAdminService>();

        return services;
    }
}
