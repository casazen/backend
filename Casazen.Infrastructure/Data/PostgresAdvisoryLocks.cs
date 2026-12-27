using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Casazen.Infrastructure.Data;

/// <summary>
/// Transaction-scoped PostgreSQL advisory locks (<c>pg_advisory_xact_lock(int, int)</c>) that serialize a
/// check-then-insert across requests and API instances (A1-14, A1-21). The lock is released by the
/// commit or rollback of the transaction that holds it. A job run that must not overlap with another run takes a
/// session-level try lock instead (<see cref="TryAcquireSessionLockAsync"/>).
/// </summary>
/// <remarks>
/// Keys use the two-integer form: the first integer is a <see cref="Scope"/>, the second a stable hash
/// of the key text. The two-integer key space never overlaps the single-<c>bigint</c> locks of
/// <c>BookingRepository</c>. A hash collision only serializes two unrelated keys of the same scope.
/// Outside PostgreSQL (EF InMemory in unit tests) nothing is locked and no transaction is opened.
/// </remarks>
internal static class PostgresAdvisoryLocks
{
    internal static (Scope, string) TrustedSupplierRelation(Guid hostOrgId, Guid supplierOrgId) =>
        (Scope.TrustedSupplierRelation, $"{hostOrgId:N}:{supplierOrgId:N}");

    internal enum Scope
    {
        OrgProvisioningUser = 1_001,

        InstitutionalSenderCutover = 21_145,
        StorefrontChat = 1_948,
        GuestHostExtra = 1_957,
        TrustedSupplierRelation = 1_975,
        WhatsAppChat = 1_984,
        WhatsAppNumber = 1_985,

        OrgSlug = 1_002,

        OrgPropertySlot = 1_003,

        OrgBillingCheckout = 1_004,

        PaymentRefund = 1_005,

        BookingCancellation = 1_006,

        VerificationPhotoRequest = 1_954,

        /// <summary>
        /// Payments the host records on one booking (key: booking id, <c>bookingId.ToString("N")</c>): the idempotency key, the
        /// balance and the insert are decided one request at a time, so a double click writes one payment and two receipts never
        /// take the booking past its total (SR-06b).
        /// </summary>
        BookingPayment = 1_340,

        SupplierInvite = 1_007,

        SupplierClaim = 1_008,

        UserDeactivation = 1_009,

        /// <summary>
        /// iCal import feeds of one property (key: property id): two sync runs of a feed (the 15-minute job and a first
        /// sync or "sync now") never write the same blocks at once (PC-10, A2-12); adding a feed (count and duplicate
        /// check) and removing one never interleave with them (PC-11). Also taken to create the export link, and to turn a
        /// block into an OTA stay or change that stay after a sync (CO-21): a sync never removes the block meanwhile.
        /// </summary>
        PropertyICalSync = 1_010,

        /// <summary>
        /// One run of the hourly stay alerts (single key, session lock held for the whole run): two runs never send the
        /// same alerts at once, even outside Hangfire's own lock (CO-10, A5-11).
        /// </summary>
        StayAlertsRun = 1_011,

        ArrivalAccessDelivery = 2_104,

        OwnerNotice = 2_161,

        OrgConnectAccount = 1_012,

        SeasonalPriceSuggestions = 1_019,

        PropertyComplianceStatus = 1_030,

        PropertyComplianceCheckRun = 1_031,

        /// <summary>
        /// STR fiscal regimes and taxpayers of one org (key: org id): the one 21% cedolare unit per taxpayer and tax year is
        /// checked and written one request at a time (CO-18, A5-22).
        /// </summary>
        OrgFiscalRegime = 1_023,

        /// <summary>
        /// One run of the daily CIN alert (single key, session lock held for the whole run): two runs never alert the same
        /// hosts at once, even outside Hangfire's own lock (CO-20, A5-31).
        /// </summary>
        CinDeadlineAlertsRun = 1_042,

        SupplierMaintenance = 1_054,

        SupplierCalendarSync = 1_065,

        /// <summary>
        /// Import of the official ISTAT comuni list (single key): the upload of an admin and the seed file of a starting
        /// instance never write the table together, and the diff of an import is computed on rows nobody else changes (SU-04).
        /// </summary>
        ComuneImport = 1_087,

        /// <summary>
        /// Official MEF tourist-tax profile of one comune (key: ISTAT code): two property creates and the monthly
        /// delta never write versions of the same comune at once.
        /// </summary>
        ComuneOfficialProfile = 1_088,

        /// <summary>
        /// Rent of one lease (key: lease id): the schedule set-up, the tenant's payment session, an offline payment, the
        /// payment webhooks and the collection job change its installments one at a time, so an installment never gets
        /// two payable PaymentIntents or an offline payment while it is paid online (LT-06).
        /// </summary>
        RentLease = 1_206,

        /// <summary>
        /// One run of the hourly tacit renewal of the long-term leases (single key, session lock held for the whole run): two runs never
        /// renew the same lease at once, even outside Hangfire's own lock (LR-14). Each lease is then renewed under its own row lock.
        /// </summary>
        LeaseTermRenewalRun = 1_208,

        /// <summary>
        /// Photo gallery of one property (key: property id): two uploads, deletions or reorders never read and rewrite the
        /// photo list at the same time, so no photo is lost (PC-04).
        /// </summary>
        PropertyPhotos = 1_074,

        /// <summary>
        /// Length-of-stay discounts of one property (key: property id): two saves of the tiers never read the stored ones at the same time, so the
        /// unique minimum of nights and the limit of five tiers are decided on rows nobody else is changing (NF-35).
        /// </summary>
        PropertyStayDiscounts = 1_075,

        /// <summary>
        /// Service catalog of one supplier (key: supplier org id, <c>orgId.ToString("N")</c>): the changes of a supplier's
        /// services (create, duplicate, edit, delete, publish, pause, photos) and the merge of duplicate supplier profiles
        /// (<c>fix-orphaned</c>) run one at a time, so the limit of services, the free slug and the photo list are never
        /// decided on a stale read (SP-02).
        /// </summary>
        SupplierServiceCatalog = 1_302,

        /// <summary>
        /// Content of the showcase of one supplier (key: supplier org id, <c>orgId.ToString("N")</c>): saving the draft, discarding it,
        /// publishing, undoing, pausing and reopening the showcase, and the merge of duplicate supplier profiles (<c>fix-orphaned</c>) run one
        /// at a time, so a save never lands on a publication that is being written and the version check is decided on the row as it is
        /// (SP-13a). Taken <b>before</b> the calendar lock of the supplier when a change also writes <c>OnlineBookingEnabled</c>.
        /// </summary>
        SupplierShowcaseContent = 1_303,

        /// <summary>
        /// One run of the daily cleanup of the images of the showcases (single key, session lock held for the whole run): two runs never remove
        /// the same files at once, even outside Hangfire's own lock (SP-13b). Each supplier is then judged under its own
        /// <see cref="SupplierShowcaseContent"/> lock, so a save never lands between the check that a file is not used and its removal.
        /// </summary>
        SupplierShowcaseMediaCleanupRun = 1_304,

        /// <summary>
        /// One run of the automatic cancellation of the service requests nobody answered (single key, session lock held for the
        /// whole run): two runs never cancel and notify the same requests at once, even outside Hangfire's own lock (SP-04, D8).
        /// </summary>
        ServiceRequestAutoCancelRun = 1_310,

        /// <summary>
        /// One run of the recurring job that follows the groups of backup suppliers (single key, session lock held for the whole run): two
        /// runs never promote a backup, open a second window or lapse the same group at once, even outside Hangfire's own lock (SP-BKP).
        /// </summary>
        ServiceRequestGroupRun = 1_314,

        /// <summary>
        /// One group of backup suppliers (key: the group id, <c>groupId.ToString("N")</c>, SP-BKP): the take of the primary or of a backup, the
        /// pre-approval of a backup, a refusal or a cancellation of a member, the host's cancellation and the pass of the job change the
        /// requests of the group one at a time, so exactly one of them has the job and the others are closed together with it. Always
        /// taken <b>before</b> the calendar lock of a supplier (<see cref="SupplierCalendarSync"/>), never after: no cycle between a take and
        /// the job that promotes a backup.
        /// </summary>
        ServiceRequestGroup = 1_315,

        /// <summary>
        /// One run of the upkeep of the bookings from the public showcases (single key, session lock held for the whole run): the
        /// holds past their expiry are deleted and the showcase requests nobody answered are cancelled and told once, even
        /// outside Hangfire's own lock (SP-10).
        /// </summary>
        ServiceRequestExpiryRun = 1_311,

        /// <summary>
        /// One run of the reminders of the day before to the customers of the public showcases (single key, session lock held for
        /// the whole run): two runs never send the same reminder at once, even outside Hangfire's own lock (SP-10).
        /// </summary>
        ServiceRequestRemindersRun = 1_312,

        /// <summary>
        /// One run of the retention of the data of the private customers of the suppliers (single key, session lock held for the
        /// whole run): two nights' runs never anonymize the same rows at once, even outside Hangfire's own lock (SP-10).
        /// </summary>
        ServiceCustomerRetentionRun = 1_313,

        /// <summary>
        /// Payment of one service request (key: the request id, <c>requestId.ToString("N")</c>): the payment session of the payer
        /// (anonymous with the link, or the signed-in host), the supplier's payment request and reminder, the offline record, and
        /// (SP-15b) the Stripe webhook and the refunds change the payment one at a time, so a request never gets two payable
        /// PaymentIntents, a link is never sent while another is being issued, and an offline record never races a payment in
        /// progress (SP-15a). The values 1_320 to 1_329 are the payments of the service requests.
        /// </summary>
        ServiceRequestPayment = 1_320,

        OrgMembership = 1_401,

        /// <summary>
        /// One run of the org membership reconcile (single key): two admin runs never create the same owners or fix the
        /// same memberships at once (AM-01). The run does not take the <see cref="OrgMembership"/> lock of every org it
        /// touches: a member write that races with it is arbitrated by the unique indexes, and the run then answers 409
        /// and saves nothing (it is idempotent, so it is simply run again).
        /// </summary>
        OrgMembershipMaintenance = 1_402,

        /// <summary>
        /// The seats of one org (key: org id, AM-02, decisions D13 and D35): the count of active members plus pending
        /// invitations and what depends on it run one at a time, like <c>CreatePropertyWithinLimitAsync</c> does for the
        /// properties. Taken to create an invitation, to send it again, to accept it, to reactivate a member and by the
        /// reminders and expiries of the maintenance job, so the last seat is given to one request only. Always taken
        /// <b>before</b> <see cref="OrgMembership"/> (and before the org's property slot when a person leaves an empty org),
        /// and for two orgs in the order of their ids: no cycle between two requests.
        /// </summary>
        OrgSeats = 1_403,

        /// <summary>
        /// One run of the org invitation maintenance (single key, session lock held for the whole run): reminders on the
        /// third day, expiry and deletion of the closed ones never run twice at once, even outside Hangfire's own lock
        /// (AM-02).
        /// </summary>
        OrgInvitationMaintenance = 1_404,

        /// <summary>
        /// One run of the retention of the activity log (single key, session lock held for the whole run): two runs never
        /// delete the same lines at once, even outside Hangfire's own lock (AM-02b).
        /// </summary>
        OrgActivityRetention = 1_405,

        HostInviteQuota = 1_410,

        HostInviteAccept = 1_411,

        HostInviteRetention = 1_412,

        OrgAccessRequest = 1_406,

        /// <summary>
        /// One run of the hourly application of the scheduled changes of rental mode (single key, session lock held for the
        /// whole run): two runs never apply or fail the same change at once, even outside Hangfire's own lock (PM-02). Each
        /// change is then applied under the dates lock of its property, so it also serializes with the bookings.
        /// </summary>
        PropertyModeChangeRun = 1_501,

        /// <summary>
        /// One run of the retention of the abandoned lease drafts (single key, session lock held for the whole run): two runs never
        /// delete the same drafts and their files at once, even outside Hangfire's own lock (LR-12, decision LR-D33).
        /// </summary>
        LeaseDraftRetentionRun = 1_207,

        /// <summary>
        /// The ConcordatoFacile checkout of one lease (key: lease id, <c>leaseId.ToString("N")</c>): two clicks on "pay" at the same time
        /// open one Stripe Checkout Session and write one pending purchase, because the second request waits and then finds and reuses the
        /// first (CF-BE, CF-FIX-FU3). Held for the whole checkout, Stripe calls included, as the checkout of the plans does.
        /// </summary>
        ConcordatoFacileCheckout = 1_209,

        /// <summary>
        /// The Openapi filing-fee checkout of one lease (key: lease id). Two clicks open one
        /// Stripe session. Same lock shape as <see cref="ConcordatoFacileCheckout"/>.
        /// </summary>
        OpenapiLeaseRegistrationCheckout = 1_212,

        ConcordatoFacilePrivacy = 1_210,

        /// <summary>
        /// The days of the leases of one property (key: property id, <c>propertyId.ToString("N")</c>): the check that no other lease covers the
        /// same days and the step that makes a lease a contract (review confirmed, handed out for signature, signature or imported contract
        /// recorded) run one at a time, so two leases of one property cannot both pass the check before either of them is written
        /// (LR-OVERLAP). Always taken after the row lock of the lease, never before it.
        /// </summary>
        LeasePeriod = 1_211,

        /// <summary>
        /// The refresh of the OAuth access token of one Octorate connection (key: connection id, <c>connectionId.ToString("N")</c>,
        /// ADR-023-R2): a new access token invalidates the previous one when that was never used, so two instances never refresh the
        /// same connection at once. The holder reads the connection again inside the lock (another one may have refreshed it) and
        /// saves the new token before releasing it. The values 20_100 to 20_199 are the Octorate connector (epic E02).
        /// </summary>
        OctorateTokenRefresh = 20_111,

        /// <summary>
        /// One reservation of Octorate in one org (key: org id and reservation id, <c>orgId.ToString("N") + ":" + reservationId</c>, E02/F02/US01/T01):
        /// the daily import, the reconciliation and the webhook handlers apply a reservation one at a time, so it is one booking and the
        /// events of its changes are recorded once each. The import takes no other lock: a channel's reservation is a fact, it is never
        /// refused for dates another booking holds.
        /// </summary>
        OctorateReservation = 20_121,

        /// <summary>
        /// One thread of an OTA conversation in one org (key: org id and Octorate thread id, <c>orgId.ToString("N") + ":" + threadId</c>,
        /// E05/F01/US01/T02): the webhook handler, the reconciliations and the import apply a thread one at a time, so it is one row and a
        /// message delivered by two of them at once is stored, and its event recorded, once. The values 20_500 to 20_599 are the messages hub
        /// (epic E05).
        /// </summary>
        OtaMessageThread = 20_511,

        /// <summary>
        /// The mirror of one CasaZen booking on Octorate (key: booking id, <c>bookingId.ToString("N")</c>, E08/F01/US01/T03): the create and the
        /// payments of a booking are sent one at a time, so a reservation is created once and a payment recorded once even when two deliveries
        /// of an event, or a retry of the host, run together. A session lock (<see cref="TryAcquireSessionLockAsync"/>): held across the
        /// commit of the attempt, the call to Octorate and the commit of its outcome; a holder that finds it taken leaves and is delivered again.
        /// </summary>
        OctorateBookingSync = 20_131,

        /// <summary>
        /// The import of the existing inventory of one OTA channel of one org (key: org id and channel code, <c>orgId.ToString("N") + ":" + code</c>,
        /// E02/F01/US03, session lock held for the whole step): two commands of the same channel, from two batches or two requests, never ask
        /// Octorate for the same room import, reservation import, calendar import or «mark connected» at once. A command that does not get the
        /// lock leaves the channel as it is: the one that holds it is doing the work, and the next command resumes from the stamps. The number is
        /// 20_132 because 20_131 is <see cref="OctorateBookingSync"/>, and a number belongs to one scope only.
        /// </summary>
        OctorateInventoryImport = 20_132,

        /// <summary>
        /// The check-in of one booking to Octorate (E03/F01/US01/T03; key: <c>{bookingId:N}:guests</c> for the send of its guests,
        /// <c>{bookingId:N}:state:{state}</c> for the push of one state): each runs one at a time (session lock, held for the whole send), so two
        /// runs never create the same guest twice nor push the same state twice. The values 20_131 and 20_132 belong to other scopes of the
        /// Octorate connector (epic E02), so this one is 20_133.
        /// </summary>
        OctorateCheckInSync = 20_133,

        /// <summary>
        /// «Collega da CasaZen» on one OTA channel of one org (key: org id and channel code, <c>orgId.ToString("N") + ":" + code</c>, E02/F01/US03,
        /// decision of 14/11/2026): the read of the connections of the org and the creates of the connections of the channel run one request at a
        /// time, held until the commit, the calls to Octorate included. Two clicks, two batches or two instances never create two connections of the
        /// same channel on one accommodation: the request that waits reads the connections again and finds the ones the first made. Not the session
        /// lock of <see cref="OctorateInventoryImport"/>: that one leaves the channel to whoever holds it, while a «Collega» waits for its turn. The
        /// values 20_131 to 20_133 belong to other scopes of the Octorate connector, so this one is 20_134.
        /// </summary>
        OctorateInventoryConnect = 20_134,

        /// <summary>
        /// The CRM profile of one guest (key: the guest id, <c>guestId.ToString("N")</c>, E07/F01/US02/T03): the sync of the booker run by the event
        /// handler and the one run by the job can reach the same guest, with no profile yet, at the same moment. The profile is made and the guest
        /// linked to it one sync at a time, and the second reads the link again inside the lock and uses the profile the first made, so no profile is
        /// left with no guest. Held only while the profile is made. The values 20_600 to 20_699 are the marketing module (epic E07).
        /// </summary>
        CrmGuestProfile = 20_612,

        /// <summary>
        /// The CRM profiles of one org (key: org id, <c>orgId.ToString("N")</c>): the dismissal and the merge of a proposal, the
        /// tags and the categories (interests, trip type) a host gives to a profile, the sync of a booker and the repair of the nightly reconcile
        /// run one at a time, so a double click merges once, two people on the same pair decide it once, a tag or an interest is never lost to a
        /// merge that moves them at the same moment, and a sync never links to a profile merged while it ran. Held for the whole change, which is
        /// saved in one go; never across a call to an outside service.
        /// </summary>
        CrmProfileMerge = 20_613,

        /// <summary>
        /// One guided panel step of the Octorate activation (key: <c>step:{id:N}</c>, E10/F01/US03/T01) or one «Do it for me» request
        /// (key: <c>assist:{id:N}</c>): the verification of a step is run by one request at a time (a session lock, held across the call to
        /// Octorate: a holder that finds it taken returns the stored state), and a staff update of a request reads it, changes it and saves it
        /// as one unit (a transaction lock), so two people never close the same request in two ways. The values 21_000 to 21_099 are the
        /// activation (epic E10).
        /// </summary>
        OnboardingPanelAssist = 21_011,

        /// <summary>
        /// The owner portfolio of one org (key: <c>orgId.ToString("N")</c>, E10/F02/US02): the write of the owner import (the owners and the
        /// ownership periods of the properties it names) and every change of the invitations of the owners (the confirm of a batch, a resend, a
        /// revoke), one at a time. Two imports of the same file never create the same owner twice, and two confirms of the same preview never
        /// send two invitations to the same owner: the second waits and then finds what the first wrote. Held until the commit.
        /// </summary>
        OwnerOnboarding = 21_041,

        /// <summary>
        /// The start of the activation of one channel or tool for one property (key: <c>orgId.ToString("N")</c> + ":" + <c>propertyId.ToString("N")</c> + ":" + portal
        /// code, E09/F02/US01/T02): two clicks, or two instances, never create two connections on the channel manager for the same property and portal,
        /// because the second waits and then finds the activation of the first. Held until the commit, the calls to the channel manager included, as the
        /// checkout of a service is. The values 20_900 to 20_999 are the marketplace (epic E09).
        /// </summary>
        MarketplaceChannelActivation = 20_931,

        Condominium = 21_042,

        MaintenancePayment = 21_043,

        /// <summary>
        /// The counter of the fiscal numbers of one org and series (key: <c>{orgId:N}:{series}</c>, E06/F01/US02/T02, NF-83): taken in the transaction
        /// that saves the document, so two issues never get the same number and a rolled-back one leaves no gap. The values 1_600 to 1_699 are the
        /// fiscal documents and the agency financial chain (epic E06).
        /// </summary>
        FiscalNumbering = 1_601,

        OwnerAccounting = 1_603,

        /// <summary>
        /// The daily run of the guest documents of one org (key: <c>{orgId:N}</c>, E12/F01/US01/T02, a session lock held for the whole run): the drafts of the stays that
        /// ended and the automatic issue of the drafts are made by one run at a time, so two runs (a retry, a manual trigger) never make two drafts of one stay.
        /// </summary>
        FiscalDocumentsDueRun = 1_602,

        /// <summary>
        /// The guest documents of one booking while a change of the booking is corrected (key: <c>{bookingId:N}</c>, E12/F01/US01/T03, held until the commit): the decision
        /// of what is left to credit and the draft of the credit note and of the new document are taken one at a time, so two events of one booking (a change and a refund
        /// delivered together) never prepare the same credit note twice.
        /// </summary>
        FiscalDocumentBooking = 1_604,

        /// <summary>
        /// The SDI state of one fiscal document (key: <c>{documentId:N}</c>, E17/F01/US02/T01, held until the commit): the submission through the provider (the call to the provider
        /// included), the outcomes the provider's webhook and the poll job record, a declaration of a document sent by hand and the start of the correction of a rejected one run one at a
        /// time, so a double click never submits a document twice and two outcomes never apply at once. Taken <b>before</b> the numbering lock (<see cref="FiscalNumbering"/>) when both are needed.
        /// </summary>
        FiscalDocumentSdi = 1_620,
        SdiDocumentQuota = 1_621,
        WorkspaceSdiOperation = 2_851,
        WorkspaceSdiSettings = 2_852,
        WorkspaceSdiQuota = 2_853,
        WorkspaceSdiIssuer = 2_854,
        PlatformFiscalInvoice = 2_810,
        PlatformFiscalNumber = 2_811,
        PlatformCommissionMonth = 2_812,

        /// <summary>
        /// The push of one calendar change to the channel manager (key: process id, <c>processId.ToString("N")</c>, E08/F05/US02/T01, a session lock held for the whole
        /// run): the immediate run enqueued after a change and the recurring job that picks up what is due never send the same chunk twice, because a run that finds
        /// the lock taken leaves and the other one does the work. The values 20_800 to 20_899 are the booking operations of the calendar workspace (epic E08).
        /// </summary>
        CalendarChangeProcess = 20_851,

        /// <summary>
        /// The owner stays of one property (key: <c>propertyId.ToString("N")</c>, E07/F07/US01/T01): a request, an approval, a rejection, a withdrawal, a
        /// cancellation and the work of the reconciliation on the stays of the property are taken one at a time, so two co-owners never get the same
        /// nights, the nights of an owner in a year are never counted twice, and a stay withdrawn while it is approved never keeps its block. Held until
        /// the commit; the dates lock of the property is taken inside it (by the block), never the other way round.
        /// </summary>
        OwnerStays = 21_071,

        /// <summary>
        /// The settings of the package of the accountant of one org (key: <c>orgId.ToString("N")</c>, E15/F01/US02): saving them and recording a send (the month an e-mail was queued for) are taken one at a time and held
        /// until the commit, so a month is sent once however many runs reach it (the job, its retry, a «send a test») and a save never lands between the check that a month was sent and the line that says so. The values
        /// 1_650 to 1_659 are the package of the accountant (epic E15).
        /// </summary>
        AccountantPackage = 1_650,

        /// <summary>
        /// The self-billed invoices (TD17) of one org (key: <c>orgId.ToString("N")</c>, E17/F01/US03/T01): the drafts of a month are made one request at a time and held until
        /// the commit, so two requests (a double click, a retry) never both find «no draft yet» for a holder, a portal and a month and make two of them.
        /// </summary>
        SelfBilling = 1_640,

        /// <summary>
        /// The automatic cleaning of one stay (key: <c>bookingId.ToString("N")</c>, E24/F01/US01/T02): the check that the stay has none, the creation of the service request or
        /// of the staff activity and the <c>StayCleaning</c> row that keys it are taken one at a time and held until the commit, so the two triggers of a stay (the check-out time
        /// and the departure the host registered) create one cleaning. The supplier's calendar lock is taken inside it (by the request), never the other way round. The values
        /// 24_000 to 24_099 are the cleaning at check-out (epic E24).
        /// </summary>
        CleaningAutomation = 24_011,

        /// <summary>
        /// The reviews of one booking of a channel (key: <c>{orgId:N}:{bookingId:N}</c>, E05/F06/US01/T02): the write of a read of the channel manager and the saving of a reply or of
        /// the host's own review are taken one at a time and held until the commit, never across the call to Octorate, so a double click, the job of the reviews and the button «Refresh»
        /// do not undo each other's state and a reply is saved, and sent, once. The values 20_500 to 20_599 are the messages hub (epic E05); 20_511 is
        /// <see cref="OtaMessageThread"/>, and this one is 20_541 because the neighbours of the same feature pick their own.
        /// </summary>
        OtaReview = 20_541,

        SwissPlacesSeed = 29_011,

        PropertyImportReview = 29_026,

        PropertyPreparation = 29_027,

        /// <summary>
        /// The callback, logout and web-origin lists of the SPA application of the environment in the shared Auth0 tenant (key: the client id of the application,
        /// <c>Auth0:HostSync:ClientId</c>, E40/F01/US02/T01, NF-141): the registration and the removal of the host of an agency read the lists, write them back in one
        /// call and read them again one at a time, held until the end (the calls to Auth0 included), so two hosts registered at once by two instances never write
        /// each other's lists away. The values 40_000 to 40_099 are the site integration (epic E40); 40_021 is its F01/US02.
        /// </summary>
        Auth0HostRegistration = 40_021,

        // The police portal of one account (key: org id and account key): two readings at once are two logins, and wrong passwords may lock the account.
        AlloggiatiAccountReceipts = 40_031,

        // The register of the verifications is a hash chain per organization (key: org id): two entries appended at once would both link to the same previous one.
        IdentityVerificationRegister = 70_501,

        OrgPropertyDefaults = 70_511,

        BookingLabels = 70_512,

        OwnerPortalSettings = 70_513,

        OrgRevenueStrategy = 70_514,

        // One case at a time for all the flows (key: org, type and id of the subject), held while a step runs: two flows never act on the same booking together.
        AgentSubject = 70_521,

        // The changes to the flows of an organization (key: org id): names, versions and owners are decided one at a time.
        AgentFlows = 70_522,

        // One call of a tool (key: org id and idempotency key), held until its outcome is written.
        AgentToolCall = 70_523,

        // The memories of an organization (key: org id): a new one is compared with all the others before it is saved.
        AgentMemory = 70_524,

        // The suggestions of a person (key: org and user id): one notice a day, whatever opens them.
        AutomationSuggestions = 70_525,

        // One answer at a time for a request to the Builder (key: id of the request), held until the answer is saved: a double click never does an action twice.
        AgentRequest = 70_526,

        // The update of one flow after a release (key: flow id): two servers never prepare the same version twice.
        AgentFlowUpdate = 70_531,

        // The lessons and the proposals of an organization (key: org id): two servers never pay for the same trial.
        AgentImprovement = 70_532,

        // The observation of the versions a person accepted (key: org id). Its own lock: the trials of the night may last longer than an hour, and going back does not wait for them.
        AgentImprovementWatch = 70_533,

        /// <summary>The writes a connected assistant asks for one person: counted and added one at a time.</summary>
        AgentOutsideRequests = 70_534,

        // The access to an outside site (key: portal connection id): one at a time, or two codes are sent and a refusal counts twice.
        AgentPortalAccess = 70_540,

        // The campaign an agent prepares (key: org, group, template and house): two calls at once never leave two copies waiting for approval.
        AgentCampaignPreparation = 70_560,
    }

    public static bool IsSupported(DbContext context) => context.Database.IsNpgsql();

    /// <summary>
    /// Opens a READ COMMITTED transaction and takes the given locks, in order. When the context already has a
    /// transaction the locks join it and <c>null</c> is returned (the owner of that transaction commits).
    /// Also <c>null</c> when the provider is not PostgreSQL, and when the parallel-save test harness is active
    /// (<see cref="IParallelSaveRendezvousInterceptor"/>): that harness holds both saves until both arrived, which
    /// cannot meet if the first party already holds the calendar lock.
    /// </summary>
    /// <remarks>
    /// READ COMMITTED on purpose: every statement after the lock sees the rows committed by the previous
    /// holder. Under REPEATABLE READ or SERIALIZABLE the snapshot would be taken by the lock statement,
    /// before the wait, and a count would miss the previous holder's insert.
    /// </remarks>
    public static async Task<IDbContextTransaction?> BeginLockedTransactionAsync(
        DbContext context,
        CancellationToken cancellationToken,
        params (Scope Scope, string Key)[] locks)
    {
        if (!IsSupported(context) || ParallelSaveHarnessIsActive(context))
            return null;

        IDbContextTransaction? transaction = null;
        if (context.Database.CurrentTransaction is null)
            transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            foreach (var (scope, key) in locks)
            {
                var scopeId = (int)scope;
                var keyHash = Hash(key);
                await context.Database.ExecuteSqlAsync(
                    $"SELECT pg_advisory_xact_lock({scopeId}, {keyHash})", cancellationToken);
            }
        }
        catch
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
            throw;
        }

        return transaction;
    }

    private static bool ParallelSaveHarnessIsActive(DbContext context)
    {
        var core = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();
        return core?.Interceptors?.OfType<IParallelSaveRendezvousInterceptor>().Any() == true;
    }

    /// <summary>
    /// Tries the session-level lock <c>pg_try_advisory_lock(scope, hash(key))</c> without waiting and keeps the connection
    /// open until the returned handle is disposed, which releases it. Returns <c>null</c> when another session holds
    /// the lock. Outside PostgreSQL there is nothing to lock: a handle that does nothing is returned.
    /// </summary>
    /// <remarks>
    /// Meant for a whole job run that commits several transactions of its own: a transaction-scoped lock would be
    /// released by the first commit. The lock also dies with the connection if the process crashes.
    /// </remarks>
    public static async Task<IAsyncDisposable?> TryAcquireSessionLockAsync(
        DbContext context,
        Scope scope,
        string key,
        CancellationToken cancellationToken,
        bool shared = false)
    {
        if (!IsSupported(context))
            return NoLock.Instance;

        var scopeId = (int)scope;
        var keyHash = Hash(key);
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var attempt = shared
                ? context.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock_shared({scopeId}, {keyHash}) AS \"Value\"")
                : context.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock({scopeId}, {keyHash}) AS \"Value\"");
            var acquired = await attempt.SingleAsync(cancellationToken);
            if (acquired)
                return new SessionLock(context, scopeId, keyHash, shared);
        }
        catch
        {
            await context.Database.CloseConnectionAsync();
            throw;
        }

        await context.Database.CloseConnectionAsync();
        return null;
    }

    internal static int Hash(string key) =>
        BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private sealed class SessionLock(DbContext context, int scopeId, int keyHash, bool shared) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (shared)
                    await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock_shared({scopeId}, {keyHash})");
                else
                    await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({scopeId}, {keyHash})");
            }
            finally
            {
                await context.Database.CloseConnectionAsync();
            }
        }
    }

    private sealed class NoLock : IAsyncDisposable
    {
        public static readonly NoLock Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
