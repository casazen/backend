using System.Reflection;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Xunit;
using AppContextEntity = Casazen.Core.Entities.AppContext;

namespace Casazen.Tests.Unit.Infrastructure;

/// <summary>
/// TN-2 architecture guard for the global tenant query filter. Every entity of <see cref="AppDbContext"/>
/// is either <see cref="ITenantOwned"/> (and then automatically filtered by the caller's org) or listed in
/// <see cref="NotTenantFiltered"/> with the reason it must stay unfiltered. Adding a DbSet that is neither
/// fails the build: decide explicitly, do not leave a tenant table without filter.
/// </summary>
public class TenantQueryFilterArchitectureTests
{
    private static readonly IReadOnlyDictionary<Type, string> NotTenantFiltered = new Dictionary<Type, string>
    {
        [typeof(OrgEntity)] = "The tenant itself: resolved by id, slug or domain for public sites, billing and onboarding, before a tenant is known.",
        [typeof(User)] = "Identity table: TenantContext reads User.OrgId to resolve the tenant (a filter here would recurse); users are looked up by their own sub, admins manage all users.",
        [typeof(UserContextMembership)] = "Authorization data keyed by UserId, read by the authorization handlers for the caller's own sub before the tenant is resolved.",
        [typeof(AppContextEntity)] = "Global catalog of application contexts (seeded reference data).",
        [typeof(Role)] = "Global role catalog (seeded reference data).",
        [typeof(RolePermission)] = "Global permission catalog (seeded reference data).",
        [typeof(OwnerUser)] = "Property owner users (ADR-011): cross-organization entities representing natural persons who own properties managed by multiple agencies (different orgs). Each OwnerUser can be linked to properties across multiple organizations. A tenant filter would incorrectly scope them to a single agency org, breaking the owner portal's ability to show properties across all agencies that manage their real estate.",

        [typeof(MarketingEventSearch)] = "Shared public event catalog keyed by municipality, country and date range. Entries contain public event names, dates, source URLs, descriptions and confidence. No property, guest or organization identifiers are stored.",
        [typeof(MetaDataDeletionRequest)] = "A data deletion request Meta makes for a person who removed the app: it names no org (the job finds the connections of every org by the Meta user id it carries), and its public status page is read by confirmation code before any tenant is known. It stores no Meta user id and no personal data.",
        [typeof(TouristTaxRate)] = "Platform reference data: tourist tax rates per comune, managed by admins and read by every org.",
        [typeof(CancellationPolicy)] = "Platform catalog of cancellation policies shared by the properties of every org.",
        [typeof(TerritorialRentAgreement)] = "Platform reference data: territorial rent agreements (canone concordato).",
        [typeof(ConcordatoRentBand)] = "Platform reference data: rent bands of a territorial agreement.",
        [typeof(TerritorialAgreementSignatory)] = "Platform reference data: signatories of a territorial agreement.",
        [typeof(HighTensionAreaComune)] = "Platform reference data: comuni in high housing-tension areas.",
        [typeof(ComuneImuChannel)] = "Platform reference data: comune office and rate receiving the canone concordato IMU communication (LT-13, A7-22), managed by admins and read by every org.",
        [typeof(RegulatoryDataAuditEntry)] = "Platform-wide audit log of admin changes to regulatory reference data (LT-13), not tenant data: written and read only by AdminCanoneConcordatoController.",
        [typeof(SeoContentPage)] = "Platform SEO content (public comune pages) managed by admins.",
        [typeof(SeoContentRevision)] = "Revisions of platform SEO content managed by admins.",
        [typeof(SeoContentReviewEvent)] = "Review audit (approve / withdraw) of platform SEO content, written by admins.",
        [typeof(SeoEvent)] = "Platform analytics of the public SEO pages (SE-04): written by the anonymous events endpoint, read by admins only as totals per comune; no org and no person (no IP, user or visitor id), deleted after Seo:Events:RetentionDays.",
        [typeof(PlatformAiBudget)] = "Platform-wide AI token budget, not per org.",
        [typeof(WorkspaceSdiConfiguration)] = "Global Openapi channel and prices. Only platform administrators can edit them, never a customer account.",
        [typeof(PlatformBillingConfiguration)] = "CasaZen's own invoice issuer and Openapi credential. Only the AdminOnly panel and platform fiscal services access this global configuration.",
        [typeof(PlatformAiSettings)] = "Platform-wide AI provider override saved from the admin panel, not per org.",
        [typeof(Casazen.Core.SupplierPayments.Entities.ServiceDisputeAiSettings)] = "Platform-wide rules of the AI first pass on disputes, saved by the staff, not per org.",
        [typeof(PresetAgentTraining)] = "Platform-wide versions and synthetic examples for the built-in agent presets.",
        [typeof(DemoEnvironmentSetting)] = "Platform-wide demo showcase switch for the staff console, one row for the installation, not per org.",
        [typeof(PendingDomainRemoval)] = "Queue of custom domains that must leave the Vercel project (BK-17): keyed by the domain, names no org, written by the owner's domain change and read only by the platform's domain-recheck job; no endpoint lists it.",
        [typeof(ProcessedStripeEvent)] = "Platform-wide Stripe webhook idempotency keys, written by the anonymous webhook.",
        [typeof(DataProtectionKey)] = "ASP.NET Core Data Protection key ring of the whole application (FD-07), not tenant data.",
        [typeof(AlloggiatiCodeEntry)] = "Platform reference data: official Alloggiati Web code tables (comuni, stati, documents), imported by admins and read by every org and by the anonymous guest portal (CO-12).",
        [typeof(AlloggiatiCodeTableImport)] = "Platform reference data: log of the admin imports of the official Alloggiati code tables, not tenant data (CO-12).",
        [typeof(Comune)] = "Platform reference data: the official ISTAT list of the comuni (SU-04), the same for every org, loaded only from the official file (seed or admin import) and read by every org, by the public comune search and by the anonymous supplier registration.",
        [typeof(ComuneImport)] = "Platform reference data: log of the imports of the official ISTAT comuni list (file, SHA-256, source, reference date, counts), written by the import and read by admins, not tenant data (SU-04).",
        [typeof(OfficialSourceFetch)] = "Platform reference data: audit of every scheduled download of an official public dataset (ISTAT, Alloggiati, tourist-tax pages of the comuni), not tenant data (RS-6, RS-7, CO-12).",
        [typeof(ComuneOfficialProfile)] = "Platform reference data: official MEF tourist-tax profile of a comune (ISTAT code), the same for every org.",
        [typeof(ComuneOfficialProfileVersion)] = "Platform reference data: versioned MEF acts of a comune; history is never tenant-scoped.",
        [typeof(SwissMunicipality)] = "Platform reference data: the official BFS/OFS/UST list of Swiss municipalities, the same for every org, loaded only from the official source (seed or admin import) and read by every org for Swiss properties (Country = 'CH').",
        [typeof(SwissLocality)] = "Platform reference data: the localities of the official swisstopo directory (postal code, add-on, name, municipality), the same for every org, loaded only from the official seed and read by every org for the locality picker and the place of a Swiss property (E29/F01/US01/T01).",
        [typeof(MarketplacePortal)] = "Platform catalog of the portals and tools of the channel manager (E09/F01, NF-54): the same for every org, cached once a day from Octorate's portal list by the refresh job and read by the marketplace of every org. It holds no org, person or booking data; which portal an org uses is MarketplaceActivation, which is tenant-owned.",
        [typeof(MarketplacePartner)] = "Platform catalog of the marketplace partners (E09/F01, PO-11, NF-59): curated by the platform admin and read by the marketplace of every org, with the visibility by plan and country as data. It holds no tenant data; which partner an org uses is MarketplaceActivation, which is tenant-owned.",
        [typeof(MarketplacePartnerText)] = "Platform catalog texts (Italian and English) of a marketplace partner (E09/F01, NF-59), a child of MarketplacePartner reached only through it: the same words for every org, no tenant data.",
        [typeof(TouristTaxExemptionReason)] = "Platform reference data: the reasons of a tourist tax exemption (NF-46), seeded, the same for every org; an administrator sets their Octorate code. No org, person or stay data.",
        [typeof(TouristTaxChannelRule)] = "Platform reference data: which channel collects the tourist tax in which comune (ADR-037-R3), added by an administrator from an official source and read for the stays of every org. No org, person or stay data.",
        [typeof(IstatRegionRule)] = "Platform reference data: the ISTAT region table (E21/F01/US01/T01, decision O6), one row for each region and autonomous province with the system of its portal, its deadline, the statistical guest fields it requires and whether the channel manager covers it. Seeded, the same for every org, written only by the platform staff behind AdminOnly and read for the properties and stays of every org. No org, person or stay data.",
        [typeof(CfSimulatedPractice)] = "Test environments only (CF-SIM): the practices of the simulated ConcordatoFacile module, which is an outside service's data and not an org's. Written and read only by CfSimulatorService behind the anonymous api/cf-simulator endpoints (404 unless ConcordatoFacile:FormMode=Simulated, which production refuses at startup) and by SimulatedConcordatoFacileApiClient; no personal data, empty and inert with FormMode=Real.",

        [typeof(ServiceRequest)] = "Two parties: host OrgId and supplier SupplierOrgId, and since SP-10 a third kind of request, from the supplier's public showcase, whose OrgId is the supplier org itself and whose customer is a private person with no account (ServiceRequestRentalContext.Showcase, PropertyId and BookingId null, CK_ServiceRequests_Context). A host-org filter would hide the request from the supplier who takes, completes or rejects it, would give a showcase request to no one, and host matching counts supplier load across orgs. Every query scopes explicitly by OrgId or SupplierOrgId (ServiceRequestService, ServiceRequestRepository); the host reads also filter on the rental context, so they never reach a showcase request even when the supplier org is also a host org.",
        [typeof(ServiceRequestPayment)] = "The payment of a service request inside CasaZen (SP-15a), with two parties and an anonymous payer: the supplier SupplierOrgId that is paid, the host PayerOrgId that pays (null for a private customer of the showcase) and, for the payer who opens the emailed link, no tenant at all, only a token. A host-org filter would hide the row from the supplier and from the payer's link. Only SupplierPaymentService (payer, supplier, webhook, jobs, refunds) touches it, always with an explicit predicate on the payment id, the PaymentIntent, the request or the payer org, or as a system job over the payments in a state (ServiceRequestPaymentTenancyTests); the platform admin's reads (SupplierPaymentAdminService, AdminOnly) are read-only projections across the suppliers.",
        [typeof(ServiceRequestGroup)] = "The group of backup suppliers of a host's request (SP-BKP): the request and the backups it was sent to with it. It belongs to the host org (OrgId) but is read and changed by more than two parties: the host, the supplier of every backup (reaching it through its own request), and a system job that works across every org. A host-org filter would hide it from the backups' suppliers and from the job. Only ServiceRequestService (the take, the pre-approval, the pass over a group, the host's view) and ServiceRequestGroupRunService (the job: ids only) touch it, always with an explicit predicate on the group id or the host org (ServiceRequestGroupTenancyTests).",
        [typeof(ServiceRequestPaymentRefund)] = "A refund of a service payment (SP-15b). It belongs to its payment, which has two parties and an anonymous payer and is not tenant-filtered, so the refund is not either: a host-org filter would hide it from the supplier and from the platform admin. Only SupplierPaymentService (the admin's refund, the webhook and the sync job) and SupplierPaymentAdminService (AdminOnly, read-only) touch it, always through the payment lock or an explicit predicate on the refund or its payment (ServiceRequestPaymentRefundTenancyTests).",
        [typeof(ServicePaymentDispute)] = "A complaint about a job paid through CasaZen and its dispute (SP-15c-c). It belongs to its payment, which has two parties and an anonymous payer and is not tenant-filtered, so the dispute is not either: a host-org filter would hide it from the supplier who must reply and from the platform admin who decides. Only SupplierPaymentService (the payer's complaint, the supplier's reply, the admin's decision, the job and the refund hook) touches it, always under the payment lock of the request or with an explicit predicate on the dispute, its payment, its request or its supplier org (ServicePaymentDisputeTenancyTests). The words of the parties are encrypted at rest and never in a log.",
        [typeof(SupplierProfile)] = "Keyed by the supplier org: hosts of every org read active profiles to match and create requests, the public showcase reads them anonymously, admins approve them. The owner reaches it as User.SupplierOrgId, which the tenant filter (User.OrgId) does not know.",
        [typeof(SupplierAvailability)] = "Supplier-org data (see SupplierProfile): written and read by the supplier through User.SupplierOrgId, read anonymously by the public showcase; every query filters by the supplier OrgId explicitly.",
        [typeof(SupplierServiceListing)] = "The supplier's price catalog (SP-02), keyed by the supplier org (OrgId = SupplierProfile.OrgId) like SupplierProfile and SupplierAvailability. A supplier acts as User.SupplierOrgId and a supplier-only account has no User.OrgId, so the host-org filter would give it zero rows. Only SupplierServiceCatalogService (and the supplier repair) touch it, always with an explicit OrgId predicate (SupplierServiceListingTenancyTests); the anonymous reads of SP-09 (public services of an active supplier) go through SupplierServiceCatalogService.ListPublicAsync and FindPublicAsync, which add the Active status of the service and of the supplier to the same statement.",
        [typeof(SupplierWorkingHours)] = "The supplier's weekly working hours (SP-03), keyed by the supplier org (OrgId = SupplierProfile.OrgId) like SupplierProfile and SupplierAvailability. A supplier acts as User.SupplierOrgId and a supplier-only account has no User.OrgId, so the host-org filter would give it zero rows. Only SupplierAgendaService (and the supplier repair) touch it, always with an explicit OrgId predicate (SupplierAgendaTenancyTests); the public slots of SP-09 are read only through ISupplierAgendaService.PlanAsync, for a supplier the public showcase service found Active, and show no label, kind or reason of closure.",
        [typeof(SupplierTimeOff)] = "The supplier's time off (SP-03), keyed by the supplier org like SupplierWorkingHours: same reason (a supplier-only account has no User.OrgId, the host-org filter would hide every row), same guard (SupplierAgendaService and the supplier repair only, explicit OrgId predicate, SupplierAgendaTenancyTests). The label is shown only in the supplier's console.",
        [typeof(SupplierBusyWindow)] = "Blocks, extra openings and calendar engagements of a supplier (SP-03, written by the iCal sync from SP-05), keyed by the supplier org like SupplierWorkingHours: same reason (a supplier-only account has no User.OrgId), same guard (SupplierAgendaService and the supplier repair only, explicit OrgId predicate, SupplierAgendaTenancyTests). The label is never public; a public read exposes only that the hours are not free.",
        [typeof(SupplierFreeCalendarEvent)] = "Events of the supplier's calendar feed that the calendar marks Available and the supplier's answer about each (they occupy their days or hours until answered), keyed by the supplier org like SupplierBusyWindow: same reason (a supplier-only account has no User.OrgId, the host-org filter would hide every row). Only SupplierFreeEventService (the supplier's own list and answer), CalendarSyncService (the sync, under the supplier's lock) and SupplierService.UpdateCalendarSyncAsync (deletes the rows when the feed is unlinked or replaced) touch it, always with an explicit OrgId predicate (SupplierFreeEventTenancyTests). The summary is personal data: never public, never sent to a host.",
        [typeof(SupplierShowcaseMedia)] = "The inventory of the images a supplier uploaded for its public showcase (SP-13b): the logo, the cover and the photos of the jobs, one row per file of its showcase folder of the public bucket. Keyed by the supplier org (OrgId = SupplierProfile.OrgId) like the content: a supplier acts as User.SupplierOrgId and a supplier-only account has no User.OrgId, so the host-org filter would hide the rows from their owner. Only SupplierShowcaseMediaService (the upload, the removal and the nightly cleanup, which is a system job over the files that are old enough and then judges each supplier alone under its content lock) and SupplierShowcaseContentService (which reads the keys of the supplier's own rows to accept an image in a save) touch it, always with an explicit OrgId predicate. A host never reads it; the files themselves are public by design, like the showcase they are on.",
        [typeof(SupplierShowcaseContent)] = "The content of the supplier's public showcase (SP-13a): the draft the supplier is writing, the published version and the one before it, one row per supplier, keyed by the supplier org (OrgId = SupplierProfile.OrgId) like SupplierSettings: same reason (a supplier-only account has no User.OrgId, the host-org filter would hide it from its owner). Only SupplierShowcaseContentService (the supplier's own draft and publication) and the supplier repair touch it, always with an explicit OrgId predicate (SupplierShowcaseContentTenancyTests); a host never reads it, and the draft never leaves the supplier's own endpoints.",
        [typeof(SupplierSettings)] = "One row of settings per supplier (SP-03: rules of the agenda, hours configured, and the columns of the next supplier tasks), the key is the supplier org like SupplierProfile: same reason (a supplier-only account has no User.OrgId), same guard (SupplierAgendaService and the supplier repair only, explicit OrgId predicate, SupplierAgendaTenancyTests).",
        [typeof(SupplierReliabilityEvent)] = "What weighs on the reliability of a supplier (SP-REL): replies in time, missed deadlines, completed jobs, disputes. Keyed by the supplier org (SupplierOrgId = SupplierProfile.OrgId) like SupplierProfile: a supplier-only account has no User.OrgId, so the host-org filter would give its owner nothing, and the writers are jobs and webhooks that belong to no org. Only SupplierReliabilityService reads and writes it, always with an explicit supplier predicate (SupplierReliabilityTenancyTests); the events and the score are never shown to anybody, hosts included: the ranking only uses them to order.",
        [typeof(ServiceCustomer)] = "A private customer of a supplier (SP-10): born when an anonymous customer checks the e-mail of a booking from the supplier's public showcase, keyed by the supplier org (OrgId = SupplierProfile.OrgId) like SupplierProfile and the agenda. The customer has no account and a supplier-only account has no User.OrgId, so the host-org filter would give no one these rows, and it must never give them to a host. Personal data (name, e-mail, phone) are encrypted at rest and found by an HMAC index. Only the booking service, the readers and the system jobs listed in ShowcaseBookingTenancyTests touch it, always with an explicit OrgId predicate (the retention and repair jobs work across suppliers on purpose).",
        [typeof(ShowcaseBookingHold)] = "A booking from a supplier's public showcase waiting for the customer's e-mail check (SP-10): keyed by the supplier org like ServiceCustomer (same reasons: the customer is anonymous, a supplier-only account has no User.OrgId, a host must never read it). Holds the slot for 30 minutes and the customer's data, encrypted at rest. Only the booking service, the hold reader of the planner and the expiry and repair jobs listed in ShowcaseBookingTenancyTests touch it, always with an explicit OrgId predicate (the expiry job deletes the expired ones of every supplier on purpose).",
        [typeof(ShowcaseInquiry)] = "A request on measure from a supplier's public showcase waiting for the customer's e-mail check (SP-10b): keyed by the supplier org like ServiceCustomer and ShowcaseBookingHold (same reasons: the customer is anonymous, a supplier-only account has no User.OrgId, a host must never read it). Holds what the customer typed, the words included, encrypted at rest, until the address is checked or the row lapses. Only ShowcaseInquiryService and the expiry and repair jobs listed in ShowcaseInquiryTenancyTests touch it, always with an explicit OrgId predicate (the expiry job deletes the expired ones of every supplier on purpose).",
        [typeof(ServiceRequestMessage)] = "One message of the thread of a request on measure (SP-10b), written by the customer or by the supplier: keyed by the supplier org (OrgId = ServiceRequest.SupplierOrgId) because the request belongs to the supplier and the customer is anonymous. The words are encrypted at rest and read only by the two parties of the request. Only the services listed in ShowcaseInquiryTenancyTests touch it, always with an explicit OrgId predicate; a host never reads one.",
        [typeof(GuestSupplierOffer)] = "Guest supplier offer simulation: explicitly scoped by the host org and property, or the supplier org for consent.",
        [typeof(GuestSupplierOrderDocument)] = "Seller PDFs belong to an order shared with its guest. Every list, upload and download scopes through supplier membership or the stay's organization, booking and property.",
        [typeof(GuestSupplierOrder)] = "Guest supplier order simulation: scoped to the stay token, host property or supplier membership; platform decisions are AdminOnly.",
        [typeof(SupplierInviteRecord)] = "Supplier invitations (of an admin, or of a host for its trusted suppliers) keyed by e-mail, read by the invited supplier before its org exists.",
        [typeof(SupplierAdminAuditEntry)] = "Platform-wide audit log of the admin actions on suppliers and invites (SU-12): suspension, reactivation, invite resend and revoke. Not tenant data: written and read only by SupplierAdminService behind the AdminOnly policy.",

        [typeof(HostInviteRecord)] = "Invite of a prospective independent host, written before any org exists for the invitee and by platform admins who have no org: InvitedByOrgId is attribution and quota scope, never a tenant filter (a filter would hide an admin's invites and the public link lookup). Only HostInviteService and HostInviteRetentionService touch it: the host endpoints always filter by the caller's own InvitedByUserId (a host never reaches another's invite), the admin endpoints are AdminOnly, the public lookup and the acceptance find the row by the SHA-256 of the secret token.",
        [typeof(HostInviteAuditEntry)] = "Append-only audit trail of the host invites (created, sent again, revoked) with the actor and the actor's org, holding no email: platform-wide like SupplierAdminAuditEntry, written in the same transaction as the change by HostInviteService and read only by it to count the daily quota of one host org (ActorOrgId predicate).",

        [typeof(PushDelivery)] = "Delivery log of the push jobs (MO-04): one row per event key and push token, written and read only by the Hangfire push delivery and receipts jobs, no endpoint; no org, no user, no text, purged after 7 days.",
        [typeof(DeviceRegistration)] = "Owned by the user (UserId), not the org: DevicesController only touches the caller's own rows and must drop the same push token from users of any org; push delivery crosses orgs by design (supplier to host) with explicit OrgId and UserId predicates. No endpoint lists devices.",

        [typeof(OtaSyncLog)] = "No reader or writer outside its unused repository (OTA partner APIs frozen, D10). Must become ITenantOwned before an endpoint exposes it.",
        [typeof(Party)] = "Reached only through its LeaseContract (tenant-filtered and owner-verified by LeaseWorkflowService); no endpoint addresses a party by its own id.",
        [typeof(LeaseRegistration)] = "Reached only through its LeaseContract (tenant-filtered, then authorized by the controller and RliRegistrationService); the provider polling job runs without tenant.",
        [typeof(LeaseEvent)] = "Append-only log reached only through its LeaseContract (tenant-filtered and owner-verified); written by services and jobs for an already verified lease.",
        [typeof(AgentAlert)] = "A problem of the agent engine as a whole, for the platform staff: a kind, a count and the hours. No org, person or case in it; read only behind AdminOnly.",
        [typeof(AgentEvaluation)] = "A round of invented cases played by the real AI outside production, started by the platform staff or by the configuration: numbers and codes, read only behind AdminOnly. The orgs it names are the ones it made for itself and deletes at the end.",
        [typeof(AgentEvaluationResult)] = "One case of an AgentEvaluation, reached only through it: codes, technical names and numbers about invented data, no org.",
        [typeof(StayTouristTaxGuest)] = "A line of a confirmed stay tourist tax (NF-46): a position, an exemption and an amount, no person. No DbSet: reached only through its StayTouristTax (tenant-filtered, found by the booking the caller was authorized for), written and erased with it.",
    };

    private static readonly Guid CallerOrgId = Guid.Parse("7a3c1d52-9f0e-4b8a-8d65-2c4e1f0b9a11");

    [Fact]
    public void EntityTypes_EveryDbSetAndModelEntity_IsTenantOwnedOrAllowListed()
    {
        using var db = NewNpgsqlContext(new FixedTenantContext(CallerOrgId, filterEnabled: true));

        var undecided = AllEntityClrTypes(db)
            .Where(t => !typeof(ITenantOwned).IsAssignableFrom(t) && !NotTenantFiltered.ContainsKey(t))
            .Select(t => t.Name)
            .Order()
            .ToList();

        Assert.True(
            undecided.Count == 0,
            "Entities neither ITenantOwned nor in the TN-2 allow-list: " + string.Join(", ", undecided)
            + ". Implement ITenantOwned (with the parent's OrgId) or add a motivated allow-list entry.");
    }

    [Fact]
    public void AllowList_EveryEntry_IsAMotivatedEntityThatIsNotTenantOwned()
    {
        using var db = NewNpgsqlContext(NullTenantContext.Instance);
        var entities = AllEntityClrTypes(db);

        Assert.All(NotTenantFiltered, entry =>
        {
            Assert.Contains(entry.Key, entities);
            Assert.False(typeof(ITenantOwned).IsAssignableFrom(entry.Key), $"{entry.Key.Name} is ITenantOwned and allow-listed");
            Assert.True(entry.Value.Length >= 40, $"{entry.Key.Name}: the reason must say why the entity stays unfiltered");
        });
    }

    [Fact]
    public void TenantOwnedEntities_InModel_CarryTheTenantQueryFilter()
    {
        using var db = NewNpgsqlContext(new FixedTenantContext(CallerOrgId, filterEnabled: true));

        var tenantOwned = db.Model.GetEntityTypes()
            .Where(e => typeof(ITenantOwned).IsAssignableFrom(e.ClrType))
            .ToList();

        Assert.True(tenantOwned.Count >= 19, $"Only {tenantOwned.Count} ITenantOwned entities in the model");
        Assert.All(tenantOwned, entityType =>
        {
            var filter = entityType.FindDeclaredQueryFilter(AppDbContext.TenantQueryFilter);
            Assert.True(filter?.Expression is not null, $"{entityType.ClrType.Name} has no tenant query filter");
            Assert.Contains(nameof(ITenantOwned.OrgId), filter!.Expression!.ToString(), StringComparison.Ordinal);
            Assert.False(entityType.FindProperty(nameof(ITenantOwned.OrgId))!.IsNullable, $"{entityType.ClrType.Name}.OrgId is nullable");
        });
    }

    [Theory]
    [InlineData(typeof(Property))]
    [InlineData(typeof(Booking))]
    [InlineData(typeof(Guest))]
    [InlineData(typeof(LeaseContract))]
    [InlineData(typeof(Payment))]
    [InlineData(typeof(PropertyFiscalYear))]
    [InlineData(typeof(RentSchedule))]
    [InlineData(typeof(RentLedgerEntry))]
    [InlineData(typeof(LeaseRegistrationAuthorization))]
    [InlineData(typeof(CalendarBlock))]
    [InlineData(typeof(PropertyICalFeed))]
    [InlineData(typeof(PropertyICalExport))]
    [InlineData(typeof(PropertyDocument))]
    [InlineData(typeof(PropertySafetyChecklist))]
    [InlineData(typeof(PropertySafetyChecklistItem))]
    [InlineData(typeof(OtaIntegration))]
    [InlineData(typeof(PricingAdapterConfig))]
    [InlineData(typeof(PricingHistory))]
    [InlineData(typeof(SeasonalPriceSuggestion))]
    [InlineData(typeof(AlloggiatiWebReport))]
    [InlineData(typeof(GuestCheckInSession))]
    [InlineData(typeof(ConsentRecord))]
    [InlineData(typeof(PlatformInvoice))]
    [InlineData(typeof(OrgMember))]
    [InlineData(typeof(OrgInvitation))]
    [InlineData(typeof(PropertyMemberAccess))]
    [InlineData(typeof(InAppNotification))]
    public void TenantQueryFilter_AuthenticatedCaller_AddsOrgIdPredicateToSql(Type entityType)
    {
        Assert.True(typeof(ITenantOwned).IsAssignableFrom(entityType));
        using var db = NewNpgsqlContext(new FixedTenantContext(CallerOrgId, filterEnabled: true));

        var sql = ToQueryString(db, entityType);

        Assert.Matches("\"OrgId\" = @", sql);
    }

    [Fact]
    public void TenantQueryFilter_IgnoreQueryFiltersByKey_RemovesOrgIdPredicate()
    {
        using var db = NewNpgsqlContext(new FixedTenantContext(CallerOrgId, filterEnabled: true));

        var sql = db.PropertyDocuments.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).ToQueryString();

        Assert.DoesNotMatch("\"OrgId\" = @", sql);
    }

    /// <summary>
    /// PC-05: EF Core's per-entity query filters propagate through <c>Include</c> — a filter declared on
    /// <see cref="Property"/> (the SoftDelete one) also narrows the joined subquery when a related entity
    /// (<see cref="Booking"/>) is included, turning the join into an <c>INNER JOIN</c> filtered by it. A query that
    /// must keep reaching a soft-deleted property's history through such a navigation (fiscal reports) needs
    /// <c>IgnoreQueryFilters([SoftDeleteQueryFilter])</c> on its own root query, not just on <c>Properties</c> reads.
    /// </summary>
    [Fact]
    public void SoftDeleteQueryFilter_PropertyReachedThroughInclude_NarrowsTheJoinedSubquery()
    {
        using var db = NewNpgsqlContext(NullTenantContext.Instance);

        var sql = db.Bookings.Include(b => b.Property).ToQueryString();

        Assert.Matches("INNER JOIN", sql);
        Assert.Matches(@"NOT \([A-Za-z0-9_]+\.""IsDeleted""\)", sql);
    }

    [Fact]
    public void SoftDeleteQueryFilter_IgnoreQueryFiltersByKeyOnTheRoot_RemovesItFromTheJoinedSubqueryToo()
    {
        using var db = NewNpgsqlContext(NullTenantContext.Instance);

        var sql = db.Bookings.Include(b => b.Property).IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter]).ToQueryString();

        Assert.DoesNotMatch(@"NOT \([A-Za-z0-9_]+\.""IsDeleted""\)", sql);
    }

    private static AppDbContext NewNpgsqlContext(ITenantContext tenant) =>
        new(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(
                    "Host=localhost;Database=casazen_design;Username=postgres;Password=postgres",
                    npgsql => npgsql.MigrationsAssembly("Casazen.Infrastructure"))
                .Options,
            tenant);

    private static HashSet<Type> AllEntityClrTypes(AppDbContext db)
    {
        var dbSetTypes = typeof(AppDbContext)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(p => p.PropertyType.GetGenericArguments()[0]);

        var modelTypes = db.Model.GetEntityTypes()
            .Where(e => !e.IsOwned() && !e.HasSharedClrType)
            .Select(e => e.ClrType);

        return dbSetTypes.Concat(modelTypes).ToHashSet();
    }

    private static string ToQueryString(AppDbContext db, Type entityType)
    {
        var set = typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!
            .MakeGenericMethod(entityType)
            .Invoke(db, null)!;
        return ((IQueryable)set).ToQueryString();
    }

    private sealed class FixedTenantContext(Guid? orgId, bool filterEnabled) : ITenantContext
    {
        public Guid? OrgId { get; } = orgId;

        public bool FilterEnabled { get; } = filterEnabled;
    }
}
