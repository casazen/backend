using Casazen.Core.Billing.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Billing.External;
using Casazen.Infrastructure.Billing.Services;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Fiscal.External;
using Casazen.Infrastructure.Fiscal.Services;

namespace Casazen.Web.Extensions;

/// <summary>
/// The entitlement, the Stripe billing of the plans, the platform invoices, the rent billing and SEPA, the condominium accounting, the bank link and
/// the lease maintenance.
/// Called by <see cref="ServiceCollectionExtensions.AddCasazenServices"/> in the position its registrations had when they were all in one method: the order of the
/// registrations matters for the services resolved as <c>IEnumerable&lt;T&gt;</c> and for the hosted services.
/// </summary>
public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddCasazenBillingServices(this IServiceCollection services)
    {
        services.AddScoped<IEntitlementService, EntitlementService>();
        services.AddScoped<IStripeBillingService, StripeBillingService>();
        services.AddScoped<IStripeSubscriptionSnapshotReader, StripeBillingService>();
        services.AddScoped<CommercialAddonPurchaseService>();
        services.AddScoped<FiscalAddonService>();
        services.AddScoped<SupplierPlanService>();
        services.AddScoped<IFiscalAddonService>(sp => sp.GetRequiredService<FiscalAddonService>());
        services.AddScoped<IBillingCheckoutService, BillingCheckoutService>();
        services.AddScoped<IStripeCustomerBilling, StripeCustomerBilling>();
        services.AddScoped<ISubscriptionPaymentService, SubscriptionPaymentService>();
        services.AddScoped<IDesignPartnerCodes, StripeDesignPartnerCodes>();
        services.AddScoped<IOrgAddonService, OrgAddonService>();
        AddOpenapiClient<OpenapiSdiClient>(services);
        AddOpenapiClient<OpenapiStorageClient>(services);
        services.AddScoped<WorkspaceSdiAccess>();
        services.AddScoped<IWorkspaceSdiAccess>(sp => sp.GetRequiredService<WorkspaceSdiAccess>());
        services.AddScoped<WorkspaceSdiBillingService>();
        services.AddScoped<PlatformBillingSettingsService>();
        services.AddScoped<PlatformInvoiceDraftService>();
        services.AddScoped<PlatformInvoiceDispatch>();
        services.AddScoped<IPlatformStripeHistory, PlatformStripeHistory>();
        services.AddScoped<IPlatformInvoiceService, PlatformInvoiceService>();
        services.AddScoped<PlatformFiscalAutomation>();
        services.AddScoped<PlatformFiscalRegister>();
        services.AddScoped<PlatformCommissionClosing>();
        services.AddScoped<IStripePaidInvoiceReader, StripePaidInvoiceReader>();
        services.AddScoped<PlatformInvoiceReconciliation>();
        services.AddScoped<IBillingEntryGate, BillingEntryGate>();
        services.AddScoped<IRentBillingService, RentBillingService>();
        services.AddScoped<ITenantRentSepaService, TenantRentSepaService>();
        services.AddScoped<CondominiumPaymentReminderService>();
        services.AddScoped<IStripeRentSepaGateway, StripeRentSepaGateway>();
        services.AddScoped<ICondominiumAccountingService, CondominiumAccountingService>();
        services.AddScoped<ITenantCondominiumSettlementService, TenantCondominiumSettlementService>();
        services.AddScoped<ITenantExpenseProposalService, TenantExpenseProposalService>();
        services.AddScoped<ICondominiumHistoricalImportService, CondominiumHistoricalImportService>();
        services.AddScoped<IAdministratorStatementReaderService, AdministratorStatementReaderService>();
        services.AddScoped<IStripeBankLinkGateway, StripeBankLinkGateway>();
        services.AddScoped<ILeaseMaintenanceService, LeaseMaintenanceService>();
        services.AddScoped<ILeaseMaintenancePaymentApplier>(sp => sp.GetRequiredService<ILeaseMaintenanceService>());
        services.AddScoped<IBankLinkService, BankLinkService>();

        return services;
    }

    private static void AddOpenapiClient<TClient>(IServiceCollection services) where TClient : class =>
        services.AddHttpClient<TClient>(http =>
        {
            http.Timeout = TimeSpan.FromSeconds(30);
            http.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        });
}
