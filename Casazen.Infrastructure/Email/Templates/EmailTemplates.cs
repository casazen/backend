using System.Globalization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Infrastructure.Email.Templates;

public static partial class EmailTemplates
{
    public static CultureInfo DefaultCulture { get; } = CultureInfo.GetCultureInfo("it-IT");

    public static partial class Names
    {
        public const string ServiceRequestCreated = "service-request-created";
        public const string ServiceRequestAutoAccepted = "service-request-auto-accepted";
        public const string ServiceRequestStatusChanged = "service-request-status-changed";
        public const string ServiceRequestPaid = "service-request-paid";
        public const string ServiceRequestCancelledToSupplier = "service-request-cancelled-to-supplier";
        public const string ServiceRequestReassignedAway = "service-request-reassigned-away";
        public const string ServiceRequestReminder = "service-request-reminder";
        public const string ServiceRequestTimeProposed = "service-request-time-proposed";
        public const string ServiceRequestProposalAnswered = "service-request-proposal-answered";
        public const string SupplierInvite = "supplier-invite";
        public const string HostInvite = "host-invite";
        public const string GuestCheckInLink = "guest-checkin-link";
        public const string GuestCheckInIncomplete = "guest-checkin-incomplete";
        public const string AlloggiatiDeadline = "alloggiati-deadline";
        public const string GuestRefundConfirmed = "guest-refund-confirmed";
        public const string GuestBookingCancelled = "guest-booking-cancelled";
        public const string HostBookingCancelledByGuest = "host-booking-cancelled-by-guest";
        public const string GuestBookingConfirmed = "guest-booking-confirmed";
        public const string HostBookingConfirmed = "host-booking-confirmed";
        public const string GuestPaymentRefundedDatesUnavailable = "guest-payment-refunded-dates-unavailable";
        public const string RliDeadlineReminder = "rli-deadline-reminder";
        public const string RliDeadlineOverdue = "rli-deadline-overdue";
        public const string QuesturaCommunicationReminder = "questura-communication-reminder";
        public const string QuesturaCommunicationOverdue = "questura-communication-overdue";
        public const string OnSiteRequestReceived = "onsite-request-received";
        public const string OnSiteRequestToHost = "onsite-request-to-host";
        public const string OnSiteRequestDeclined = "onsite-request-declined";
        public const string OnSiteRequestExpired = "onsite-request-expired";
        public const string GuestDeferredChargeFailed = "guest-deferred-charge-failed";
        public const string HostDeferredChargeFailed = "host-deferred-charge-failed";
        public const string HostDeferredChargeCancelled = "host-deferred-charge-cancelled";
    }

    public static string ServiceCategoryKey(string code) => $"ServiceCategory_{code}";

    public static string ServiceCategoryLabel(CultureInfo culture, string category) =>
        ServiceCategories.IsKnown(category)
            ? EmailTexts.Get(ServiceCategoryKey(category), culture)
            : category;

    /// <summary>
    /// New service request, to the supplier. Before the take (decision D9, SP-04) it names only the comune of the property
    /// and, when the request has them, the time and the amount: never the name of the property nor the host's notes, which
    /// the supplier sees once it took the request.
    /// </summary>
    public static EmailContent ServiceRequestCreated(
        CultureInfo culture,
        string supplierName,
        string category,
        string comune,
        string inboxUrl,
        DateTime? scheduledStartUtc = null,
        int? amountCents = null, string? currency = null)
    {
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("ServiceRequestCreated_Greeting", supplierName)
            .Paragraph("ServiceRequestCreated_Body", ServiceCategoryLabel(culture, category), comune);
        if (scheduledStartUtc is { } scheduledStart)
            builder.Paragraph("ServiceRequestCreated_When", builder.FormatInstant(scheduledStart));
        if (amountCents is { } amount)
            builder.Paragraph("ServiceRequestCreated_Price", FormatMoney(amount, currency, culture));

        return builder
            .Muted("ServiceRequestCreated_Hint")
            .Button("ServiceRequestCreated_Cta", inboxUrl)
            .Build("ServiceRequestCreated_Subject", comune);
    }

    public static EmailContent ServiceRequestAutoAccepted(
        CultureInfo culture,
        string supplierName,
        string category,
        string comune,
        string inboxUrl,
        DateTime? scheduledStartUtc = null,
        int? amountCents = null, string? currency = null)
    {
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("ServiceRequestCreated_Greeting", supplierName)
            .Paragraph("ServiceRequestAutoAccepted_Body", ServiceCategoryLabel(culture, category), comune);
        if (scheduledStartUtc is { } scheduledStart)
            builder.Paragraph("ServiceRequestCreated_When", builder.FormatInstant(scheduledStart));
        if (amountCents is { } amount)
            builder.Paragraph("ServiceRequestCreated_Price", FormatMoney(amount, currency, culture));

        return builder
            .Muted("ServiceRequestAutoAccepted_Hint")
            .Button("ServiceRequestCreated_Cta", inboxUrl)
            .Build("ServiceRequestAutoAccepted_Subject", comune);
    }

    public sealed record ServiceRequestCompletionEmail(int? FinalAmountCents, bool AmountNeedsConfirmation, int TolerancePercent, string? Notes);

    /// <summary>
    /// What happened to a service request, to the host: taken, started, completed, rejected by the supplier, or cancelled by the
    /// supplier or by CasaZen (no answer in time). <c>null</c> when the status has no email to the host: a new request and a
    /// paid one are the host's own doing, a request the host cancelled is not told back to it, and an unknown status sends
    /// nothing (SP-04: before, an unknown status threw and was logged as an error).
    /// </summary>
    /// <param name="reason">The supplier's reason, for a rejection or a cancellation by the supplier.</param>
    /// <param name="cancelledBy">Who cancelled the request, for <see cref="ServiceRequestStatus.Annullato"/>.</param>
    /// <param name="completion">The final amount and notes, for <see cref="ServiceRequestStatus.Completato"/>.</param>
    /// <param name="scheduledStartUtc">The time of the work, for <see cref="ServiceRequestStatus.PresoInCarico"/>.</param>
    public static EmailContent? ServiceRequestStatusChanged(
        CultureInfo culture,
        ServiceRequestStatus status,
        string category,
        string propertyName,
        string? reason = null,
        ServiceRequestActorParty? cancelledBy = null,
        ServiceRequestCompletionEmail? completion = null,
        DateTime? scheduledStartUtc = null, string? currency = null)
    {
        var prefix = status switch
        {
            ServiceRequestStatus.PresoInCarico => "ServiceRequestTaken",
            ServiceRequestStatus.InCorso => "ServiceRequestStarted",
            ServiceRequestStatus.Completato => "ServiceRequestCompleted",
            ServiceRequestStatus.Rifiutato => "ServiceRequestRejected",
            ServiceRequestStatus.Annullato when cancelledBy == ServiceRequestActorParty.Supplier => "ServiceRequestCancelledBySupplier",
            ServiceRequestStatus.Annullato when cancelledBy == ServiceRequestActorParty.System => "ServiceRequestCancelledNoResponse",
            _ => null,
        };
        if (prefix is null)
            return null;

        var builder = new EmailHtmlBuilder(culture).Paragraph($"{prefix}_Body", ServiceCategoryLabel(culture, category), propertyName);
        switch (status)
        {
            case ServiceRequestStatus.PresoInCarico when scheduledStartUtc is { } scheduledStart:
                builder.Paragraph("ServiceRequestTaken_When", builder.FormatInstant(scheduledStart));
                break;
            case ServiceRequestStatus.Completato when completion is not null:
                if (completion.FinalAmountCents is { } finalAmount)
                    builder.Paragraph("ServiceRequestCompleted_Amount", FormatMoney(finalAmount, currency, culture));
                if (completion.AmountNeedsConfirmation)
                    builder.Muted("ServiceRequestCompleted_OverQuote", completion.TolerancePercent);
                builder.Quote("ServiceRequestCompleted_NotesLabel", completion.Notes);
                break;
            case ServiceRequestStatus.Rifiutato:
                builder.Quote("ServiceRequestRejected_ReasonLabel", reason);
                break;
            case ServiceRequestStatus.Annullato when cancelledBy == ServiceRequestActorParty.Supplier:
                builder.Quote("ServiceRequestCancelled_ReasonLabel", reason);
                break;
            case ServiceRequestStatus.Annullato:
                builder.Muted("ServiceRequestCancelledNoResponse_Hint");
                break;
        }

        return builder.Build($"{prefix}_Subject", propertyName);
    }

    public static EmailContent ServiceRequestCancelledToSupplier(
        CultureInfo culture,
        string supplierName,
        string category,
        string comune,
        ServiceRequestActorParty cancelledBy,
        string? reason,
        string inboxUrl,
        bool lostPoints = false)
    {
        var prefix = cancelledBy == ServiceRequestActorParty.System ? "ServiceRequestExpired" : "ServiceRequestCancelledByHost";
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph($"{prefix}_Greeting", supplierName)
            .Paragraph($"{prefix}_Body", ServiceCategoryLabel(culture, category), comune);
        if (cancelledBy == ServiceRequestActorParty.Host)
            builder.Quote("ServiceRequestCancelled_ReasonLabel", reason);
        if (cancelledBy == ServiceRequestActorParty.System && lostPoints)
            builder.Muted("ServiceRequestExpired_PointsHint");

        return builder
            .Button("ServiceRequestCreated_Cta", inboxUrl)
            .Build($"{prefix}_Subject", comune);
    }

    public static EmailContent ServiceRequestReassignedAway(
        CultureInfo culture,
        string supplierName,
        string category,
        string comune,
        string inboxUrl) =>
        new EmailHtmlBuilder(culture)
            .Paragraph("ServiceRequestCreated_Greeting", supplierName)
            .Paragraph("ServiceRequestReassignedAway_Body", ServiceCategoryLabel(culture, category), comune)
            .Muted("ServiceRequestReassignedAway_Hint")
            .Button("ServiceRequestCreated_Cta", inboxUrl)
            .Build("ServiceRequestReassignedAway_Subject", comune);

    public static EmailContent OpenCleaning(string place, bool host) =>
        new EmailHtmlBuilder(DefaultCulture)
            .Paragraph(host ? "CleaningOpen_Host" : "CleaningOpen_Supplier", place)
            .Build("CleaningOpen_Subject", place);

    public static EmailContent CleaningTime(string supplierName, string comune, string when, string inboxUrl) =>
        new EmailHtmlBuilder(DefaultCulture)
            .Paragraph("ServiceRequestReminder_Greeting", supplierName)
            .Paragraph("CleaningTime_Body", comune, when)
            .Button("ServiceRequestReminder_Cta", inboxUrl)
            .Build("CleaningTime_Subject", comune);

    public static EmailContent ServiceRequestReminder(
        CultureInfo culture,
        string supplierName,
        string category,
        string comune,
        string inboxUrl) =>
        new EmailHtmlBuilder(culture)
            .Paragraph("ServiceRequestReminder_Greeting", supplierName)
            .Paragraph("ServiceRequestReminder_Body", ServiceCategoryLabel(culture, category), comune)
            .Button("ServiceRequestReminder_Cta", inboxUrl)
            .Build("ServiceRequestReminder_Subject", comune);

    public static EmailContent ServiceRequestTimeProposed(
        CultureInfo culture,
        string category,
        string propertyName,
        DateTime proposedStartUtc,
        DateTime proposedEndUtc,
        string? message,
        string? hostUrl)
    {
        var builder = new EmailHtmlBuilder(culture);
        builder.Paragraph(
            "ServiceRequestTimeProposed_Body",
            ServiceCategoryLabel(culture, category),
            propertyName,
            FormatInterval(builder, proposedStartUtc, proposedEndUtc));
        builder.Quote("ServiceRequestTimeProposed_MessageLabel", message);
        builder.Muted("ServiceRequestTimeProposed_Hint");
        if (hostUrl is not null)
            builder.Button("ServiceRequestTimeProposed_Cta", hostUrl);

        return builder.Build("ServiceRequestTimeProposed_Subject", propertyName);
    }

    public static EmailContent ServiceRequestProposalAnswered(
        CultureInfo culture,
        string supplierName,
        string category,
        string comune,
        bool accepted,
        string inboxUrl)
    {
        var prefix = accepted ? "ServiceRequestProposalAccepted" : "ServiceRequestProposalRejected";
        return new EmailHtmlBuilder(culture)
            .Paragraph($"{prefix}_Greeting", supplierName)
            .Paragraph($"{prefix}_Body", ServiceCategoryLabel(culture, category), comune)
            .Button($"{prefix}_Cta", inboxUrl)
            .Build($"{prefix}_Subject", comune);
    }

    internal static string FormatEuro(int amountCents, CultureInfo culture) =>
        $"{(amountCents / 100m).ToString("N2", culture)} €";

    // An amount of a supplier's request or payment, in the currency of the request: the euro as the texts have always written it, any other with its code.
    internal static string FormatMoney(int amountCents, string? currency, CultureInfo culture) =>
        Casazen.Core.Services.StayCurrency.Normalize(currency) == Casazen.Core.Services.StayCurrency.Euro
            ? FormatEuro(amountCents, culture)
            : Money(amountCents / 100m, currency, culture);

    private static string FormatInterval(EmailHtmlBuilder builder, DateTime startUtc, DateTime endUtc)
    {
        var endLocal = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(endUtc, DateTimeKind.Utc), Casazen.Core.Utilities.RomeCalendar.TimeZone);
        return $"{builder.FormatInstant(startUtc)}–{endLocal.ToString("HH:mm", builder.Culture)}";
    }

    public static EmailContent ServiceRequestPaid(
        CultureInfo culture,
        string supplierName,
        string category,
        string propertyName,
        string inboxUrl) =>
        new EmailHtmlBuilder(culture)
            .Paragraph("ServiceRequestPaid_Greeting", supplierName)
            .Paragraph("ServiceRequestPaid_Body", ServiceCategoryLabel(culture, category), propertyName)
            .Muted("ServiceRequestPaid_Hint")
            .Button("ServiceRequestPaid_Cta", inboxUrl)
            .Build("ServiceRequestPaid_Subject", propertyName);

    public static EmailContent SupplierInvite(
        CultureInfo culture,
        string email,
        string comune,
        string? message,
        string signupUrl,
        DateTime expiresAtUtc)
    {
        var builder = new EmailHtmlBuilder(culture);
        return builder
            .Heading("SupplierInvite_Title")
            .Paragraph("SupplierInvite_Body", comune)
            .Muted("SupplierInvite_EmailHint", email)
            .Paragraph("SupplierInvite_NextSteps")
            .Quote("SupplierInvite_MessageLabel", message)
            .Button("SupplierInvite_Cta", signupUrl)
            .LinkFallback("SupplierInvite_LinkFallback", signupUrl)
            .Muted("SupplierInvite_Expires", builder.FormatInstant(expiresAtUtc))
            .Build("SupplierInvite_Subject") with
        {
            AccountInvitation = new("supplier", signupUrl, expiresAtUtc),
        };
    }

    public static EmailContent HostInvite(
        CultureInfo culture,
        string email,
        string? inviterName,
        string? message,
        string signupUrl,
        DateTime expiresAtUtc,
        bool isAgency = false)
    {
        var builder = new EmailHtmlBuilder(culture);
        builder.Heading("HostInvite_Title");
        if (string.IsNullOrWhiteSpace(inviterName))
            builder.Paragraph(isAgency ? "AgencyInvite_Body" : "HostInvite_BodyFromTeam");
        else
            builder.Paragraph("HostInvite_BodyFromHost", inviterName);

        return builder
            .Muted("HostInvite_EmailHint", email)
            .Paragraph(isAgency ? "AgencyInvite_NextSteps" : "HostInvite_NextSteps")
            .Quote("HostInvite_MessageLabel", message)
            .Button("HostInvite_Cta", signupUrl)
            .LinkFallback("HostInvite_LinkFallback", signupUrl)
            .Muted("HostInvite_Expires", builder.FormatInstant(expiresAtUtc))
            .Build(isAgency ? "AgencyInvite_Subject" : "HostInvite_Subject") with
        {
            AccountInvitation = new("host", signupUrl, expiresAtUtc),
        };
    }

    private static string InvoiceLink(string checkInUrl) =>
        Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(checkInUrl, "invoice", "1");

    public static EmailContent GuestCheckInLink(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        string checkInUrl,
        DateTime expiresAtUtc,
        GuestEmailBranding? branding = null)
    {
        var builder = new EmailHtmlBuilder(culture, branding);
        return builder
            .Paragraph("GuestCheckInLink_Greeting", guestName)
            .Paragraph("GuestCheckInLink_Body", propertyName, checkInDate)
            .Paragraph("GuestCheckInLink_Instructions")
            .Paragraph("Guest_InvoiceRequest")
            .Button("GuestCheckInLink_Cta", checkInUrl)
            .Button("Guest_InvoiceCta", InvoiceLink(checkInUrl))
            .Muted("GuestCheckInLink_Validity", builder.FormatInstant(expiresAtUtc))
            .Build("GuestCheckInLink_Subject", propertyName);
    }

    /// <summary>
    /// The one reminder of the check-in data still missing just before arrival, to the booker (NF-40, AC-NF40-3), in the language of the
    /// guest page (Italian, English, German, French or Spanish). Transactional: the booker's contact e-mail only, no promotion, no marketing
    /// consent needed. It carries a new link and says that it replaces the one sent before (the answers are not kept on the server before the
    /// submit, so nothing is lost).
    /// </summary>
    public static EmailContent GuestCheckInReminder(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        string checkInUrl,
        DateTime expiresAtUtc,
        GuestEmailBranding? branding = null,
        bool documentCorrection = false,
        bool identityPending = false)
    {
        var builder = new EmailHtmlBuilder(culture, branding);
        var body = documentCorrection ? "GuestCheckInReminder_Document"
            : identityPending ? "GuestCheckInReminder_Identity"
            : "GuestCheckInReminder_Body";
        return builder
            .Paragraph("GuestCheckInReminder_Greeting", guestName)
            .Paragraph(body, propertyName, checkInDate)
            .Paragraph("Guest_InvoiceRequest")
            .Button("GuestCheckInReminder_Cta", checkInUrl)
            .Button("Guest_InvoiceCta", InvoiceLink(checkInUrl))
            .Muted("GuestCheckInReminder_Validity", builder.FormatInstant(expiresAtUtc))
            .Build("GuestCheckInReminder_Subject", propertyName);
    }

    /// <summary>
    /// Guest data for the Alloggiati communication still missing the day before arrival, to the host (first stage of the
    /// stay alerts, CO-10). <paramref name="bookingUrl"/>: the booking in the console, when known.
    /// </summary>
    public static EmailContent GuestCheckInIncomplete(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        string? bookingUrl = null) =>
        WithBookingLink(
                new EmailHtmlBuilder(culture)
                    .Paragraph("GuestCheckInIncomplete_Body", guestName, propertyName, checkInDate)
                    .Paragraph("GuestCheckInIncomplete_Action"),
                bookingUrl)
            .Build("GuestCheckInIncomplete_Subject", propertyName, checkInDate);

    /// <summary>
    /// Alloggiati Web communication not sent with its deadline approaching, to the host (CO-10). The term (24 or 6 hours
    /// from arrival) is always stated; the exact deadline only when the arrival is registered
    /// (<paramref name="deadlineUtc"/>, shown in Italian time). <paramref name="bookingUrl"/>: the booking in the console.
    /// </summary>
    public static EmailContent AlloggiatiDeadline(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        bool shortStay = false,
        DateTime? deadlineUtc = null,
        string? bookingUrl = null)
    {
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("AlloggiatiDeadline_Body", guestName, propertyName, checkInDate)
            .Paragraph(shortStay ? "AlloggiatiDeadline_Term6" : "AlloggiatiDeadline_Term24");
        builder = deadlineUtc is { } deadline
            ? builder.Paragraph("AlloggiatiDeadline_DeadlineAt", builder.FormatInstant(deadline))
            : builder.Muted("AlloggiatiDeadline_ArrivalNotRegistered");
        return WithBookingLink(builder.Paragraph("AlloggiatiDeadline_Action"), bookingUrl)
            .Build("AlloggiatiDeadline_Subject", propertyName, checkInDate);
    }

    public static EmailContent GuestRefundConfirmed(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        decimal amountEur,
        string currency = Casazen.Core.Services.StayCurrency.Default,
        GuestEmailBranding? branding = null) =>
        new EmailHtmlBuilder(culture, branding)
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph("GuestRefundConfirmed_Body", Money(amountEur, currency, culture), propertyName, checkInDate)
            .Paragraph("GuestRefundConfirmed_Method")
            .Muted("GuestRefundConfirmed_Timing")
            .Build("GuestRefundConfirmed_Subject", propertyName);

    public static EmailContent GuestPaymentRefundedDatesUnavailable(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        DateTime checkOutDate,
        decimal amountEur,
        string currency = Casazen.Core.Services.StayCurrency.Default,
        GuestEmailBranding? branding = null) =>
        new EmailHtmlBuilder(culture, branding)
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph("GuestPaymentRefundedDatesUnavailable_Body", propertyName, checkInDate, checkOutDate)
            .Paragraph("GuestPaymentRefundedDatesUnavailable_Refund", Money(amountEur, currency, culture))
            .Paragraph("GuestRefundConfirmed_Method")
            .Muted("GuestRefundConfirmed_Timing")
            .Build("GuestPaymentRefundedDatesUnavailable_Subject", propertyName);

    /// <summary>
    /// The host cancelled the booking, to the guest (PC-07, A2-08; one email with the refund, BK-10); or, with
    /// <paramref name="cause"/> <see cref="BookingCancellationEmailCause.DeferredPaymentNotCompleted"/>, the system cancelled
    /// a "Paga più tardi" booking whose payment was not completed (BK-08: nothing was charged); or, with
    /// <see cref="BookingCancellationEmailCause.Guest"/>, the guest cancelled it themselves (DB-08a): the email confirms it, says
    /// what the policy kept (<paramref name="retainedEur"/>), that the refund usually takes 5-10 days, and asks the guest to tell the
    /// host if it was not them (DB-D3).
    /// <paramref name="refundedEur"/> is what Stripe already confirmed at the cancellation: that refund gets no separate
    /// <see cref="GuestRefundConfirmed"/>. <paramref name="refundStartedEur"/> is what Stripe has not confirmed yet: its
    /// <see cref="GuestRefundConfirmed"/> follows. Amounts in <paramref name="currency"/>, the one of the property; the host's reason is
    /// never passed here.
    /// </summary>
    public static EmailContent GuestBookingCancelled(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        DateTime checkOutDate,
        decimal refundedEur,
        decimal refundStartedEur,
        BookingHostContact hostContact,
        BookingCancellationEmailCause cause = BookingCancellationEmailCause.Host,
        decimal retainedEur = 0m,
        string currency = Casazen.Core.Services.StayCurrency.Default,
        GuestEmailBranding? branding = null)
    {
        var byGuest = cause == BookingCancellationEmailCause.Guest;
        var builder = new EmailHtmlBuilder(culture, branding)
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph(
                cause switch
                {
                    BookingCancellationEmailCause.DeferredPaymentNotCompleted => "GuestBookingCancelled_BodyUnpaid",
                    BookingCancellationEmailCause.Guest => "GuestBookingCancelled_BodyByGuest",
                    _ => "GuestBookingCancelled_Body",
                },
                propertyName,
                checkInDate,
                checkOutDate);
        if (cause == BookingCancellationEmailCause.DeferredPaymentNotCompleted && refundStartedEur + retainedEur <= 0m)
            builder.Paragraph("GuestBookingCancelled_NoCharge");
        if (refundedEur > 0m)
        {
            builder
                .Paragraph("GuestBookingCancelled_Refunded", Money(refundedEur, currency, culture))
                .Paragraph("GuestRefundConfirmed_Method")
                .Muted(byGuest ? "GuestBookingCancelled_RefundTimingByGuest" : "GuestRefundConfirmed_Timing");
        }

        if (refundStartedEur > 0m)
        {
            builder.Paragraph("GuestBookingCancelled_Refund", Money(refundStartedEur, currency, culture));
            if (byGuest)
                builder.Muted("GuestBookingCancelled_RefundTimingByGuest");
        }

        if (retainedEur > 0m && cause != BookingCancellationEmailCause.Host)
            builder.Paragraph("GuestBookingCancelled_Retained", Money(retainedEur, currency, culture));
        if (byGuest)
            builder.Muted("GuestBookingCancelled_NotYou");

        return ContactHost(builder, hostContact).Build("GuestBookingCancelled_Subject", propertyName);
    }

    public static EmailContent HostBookingCancelledByGuest(
        CultureInfo culture,
        string guestFullName,
        BookingEmailSummary booking,
        decimal refundedEur,
        decimal retainedEur,
        string bookingUrl)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("HostBookingCancelledByGuest_Body", guestFullName, booking.PropertyName, booking.CheckInDate, booking.CheckOutDate)
            .Paragraph("HostBookingCancelledByGuest_Dates");
        if (refundedEur > 0m)
            builder.Paragraph("HostBookingCancelledByGuest_Refund", Money(refundedEur, booking.Currency, culture));
        if (retainedEur > 0m)
            builder.Paragraph("HostBookingCancelledByGuest_Retained", Money(retainedEur, booking.Currency, culture));

        return builder
            .Paragraph("Booking_Code", booking.BookingCode)
            .Button("HostBookingConfirmed_Cta", bookingUrl)
            .LinkFallback("Booking_LinkFallback", bookingUrl)
            .Build("HostBookingCancelledByGuest_Subject", booking.PropertyName, booking.CheckInDate);
    }

    /// <summary>
    /// The booking is confirmed, to the guest (BK-10, A3-11, #58): booking code, stay, amounts with the tourist tax
    /// (BK-03), what was paid or how it will be paid, link to "Le mie prenotazioni" and the host's public contact. With
    /// <paramref name="stayUrl"/> (E50/F01/US03/T03, only while the guest portal is on) the stay link is its first button.
    /// One template for every way a booking becomes confirmed (<paramref name="kind"/>): it replaces the BK-04 late
    /// payment and the BK-06 "request accepted" emails. <paramref name="paidEur"/> is what Stripe collected;
    /// <paramref name="deferredChargeDate"/> the day of the deferred charge, when known. <paramref name="checkIn"/> is what the email
    /// says about the online check-in (E23/F02/US01/T01): the link itself when the check-in is already open, the day the link arrives, or
    /// where to request it; <c>null</c> says nothing about it (the check-in is not needed or already done).
    /// </summary>
    public static EmailContent GuestBookingConfirmed(
        CultureInfo culture,
        string guestName,
        BookingEmailSummary booking,
        BookingConfirmationKind kind,
        decimal paidEur,
        DateTime? deferredChargeDate,
        BookingHostContact hostContact,
        string myBookingsUrl,
        BookingCheckInNotice? checkIn = null,
        GuestEmailBranding? branding = null,
        string? stayUrl = null,
        decimal balanceAfterDeposit = 0m)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var builder = new EmailHtmlBuilder(culture, branding)
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph(
                kind == BookingConfirmationKind.OnSite ? "GuestBookingConfirmed_BodyOnSite" : "GuestBookingConfirmed_Body",
                booking.PropertyName,
                booking.CheckInDate,
                booking.CheckOutDate);
        if (kind == BookingConfirmationKind.PaidOnlineLate)
            builder.Paragraph("GuestBookingConfirmed_Late");

        builder.Paragraph("Booking_Code", booking.BookingCode).List(SummaryLines(booking, culture));
        switch (kind)
        {
            case BookingConfirmationKind.PaidOnline or BookingConfirmationKind.PaidOnlineLate:
                if (paidEur > 0m)
                    builder.Paragraph("GuestBookingConfirmed_Paid", Money(paidEur, booking.Currency, culture));
                if (balanceAfterDeposit > 0m && deferredChargeDate is { } balanceDay)
                    builder.Paragraph("GuestBookingConfirmed_Balance", Money(balanceAfterDeposit, booking.Currency, culture), balanceDay);
                break;
            case BookingConfirmationKind.DeferredCharge:
                builder.Paragraph(
                    DeferredKey("GuestBookingConfirmed", deferredChargeDate), Money(booking.Total, booking.Currency, culture), deferredChargeDate);
                break;
            case BookingConfirmationKind.OnSite:
                builder.Paragraph("GuestBookingConfirmed_OnSite", Money(booking.Total, booking.Currency, culture));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown confirmation kind.");
        }

        if (stayUrl is not null)
        {
            builder
                .Paragraph("GuestBookingConfirmed_StayLink")
                .Button("Guest_StayLinkCta", stayUrl)
                .LinkFallback("Booking_LinkFallback", stayUrl);
        }

        CheckInBlock(builder, checkIn);
        builder.Paragraph("Guest_InvoiceRequest");
        if (checkIn?.LinkUrl is { } invoiceLink)
            builder.Button("Guest_InvoiceCta", InvoiceLink(invoiceLink));
        builder
            .Button("Booking_MyBookingsCta", myBookingsUrl)
            .LinkFallback("Booking_LinkFallback", myBookingsUrl)
            .Muted("Booking_FindIt");
        ContactHost(builder, hostContact);
        if ((kind is BookingConfirmationKind.PaidOnline or BookingConfirmationKind.PaidOnlineLate) && paidEur > 0m)
            builder.Muted("GuestBookingConfirmed_NotFiscal");

        return builder.Build("GuestBookingConfirmed_Subject", booking.PropertyName);
    }

    private static void CheckInBlock(EmailHtmlBuilder builder, BookingCheckInNotice? checkIn)
    {
        if (checkIn is null)
            return;

        if (checkIn.LinkUrl is { } link)
        {
            builder
                .Paragraph("GuestBookingConfirmed_CheckInOpen")
                .Button("GuestBookingConfirmed_CheckInCta", link)
                .LinkFallback("Booking_LinkFallback", link);
            if (checkIn.LinkExpiresAtUtc is { } expiresAtUtc)
                builder.Muted("GuestCheckInLink_Validity", builder.FormatInstant(expiresAtUtc));

            return;
        }

        if (checkIn.LinkArrivesOn is { } day)
            builder.Paragraph("GuestBookingConfirmed_CheckInOn", day);
        else
            builder.Paragraph("GuestBookingConfirmed_CheckInRequest");
    }

    public static EmailContent HostBookingConfirmed(
        CultureInfo culture,
        string guestFullName,
        BookingEmailSummary booking,
        BookingConfirmationKind kind,
        decimal paidEur,
        DateTime? deferredChargeDate,
        string bookingUrl,
        decimal balanceAfterDeposit = 0m)
    {
        ArgumentNullException.ThrowIfNull(booking);
        if (kind is not (BookingConfirmationKind.PaidOnline or BookingConfirmationKind.PaidOnlineLate or BookingConfirmationKind.DeferredCharge))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The host confirmed this booking: no host email.");

        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("HostBookingConfirmed_Body", guestFullName, booking.PropertyName, booking.CheckInDate, booking.CheckOutDate);
        if (kind == BookingConfirmationKind.PaidOnlineLate)
            builder.Paragraph("HostBookingConfirmed_Late");

        builder.Paragraph("Booking_Code", booking.BookingCode).List(SummaryLines(booking, culture));
        if (kind == BookingConfirmationKind.DeferredCharge)
        {
            builder.Paragraph(
                DeferredKey("HostBookingConfirmed", deferredChargeDate), Money(booking.Total, booking.Currency, culture), deferredChargeDate);
        }
        else if (paidEur > 0m)
        {
            builder.Paragraph("HostBookingConfirmed_Paid", Money(paidEur, booking.Currency, culture));
            if (balanceAfterDeposit > 0m && deferredChargeDate is { } balanceDay)
                builder.Paragraph("HostBookingConfirmed_Balance", Money(balanceAfterDeposit, booking.Currency, culture), balanceDay);
        }

        return builder
            .Button("HostBookingConfirmed_Cta", bookingUrl)
            .LinkFallback("Booking_LinkFallback", bookingUrl)
            .Build("HostBookingConfirmed_Subject", booking.PropertyName, booking.CheckInDate);
    }

    public static EmailContent RliDeadlineReminder(
        CultureInfo culture,
        string propertyName,
        DateTime registrationDeadline,
        int daysRemaining,
        bool contractNotSignedYet = false)
    {
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("RliDeadlineReminder_Body", propertyName, registrationDeadline, daysRemaining);
        if (contractNotSignedYet)
            builder.Paragraph("RliDeadline_NotSignedYet");
        return builder
            .Paragraph("RliDeadline_Responsibility")
            .Build("RliDeadlineReminder_Subject", propertyName, registrationDeadline);
    }

    public static EmailContent RliDeadlineOverdue(
        CultureInfo culture,
        string propertyName,
        DateTime registrationDeadline,
        bool contractNotSignedYet = false)
    {
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("RliDeadlineOverdue_Body", propertyName, registrationDeadline);
        if (contractNotSignedYet)
            builder.Paragraph("RliDeadline_NotSignedYet");
        return builder
            .Paragraph("RliDeadline_Responsibility")
            .Build("RliDeadlineOverdue_Subject", propertyName);
    }

    public static EmailContent OnSiteRequestReceived(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        DateTime checkOutDate,
        decimal amountEur,
        string confirmUrl,
        DateTime confirmByUtc,
        string currency = Casazen.Core.Services.StayCurrency.Default)
    {
        var builder = new EmailHtmlBuilder(culture);
        return builder
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph("OnSiteRequestReceived_Body", propertyName, checkInDate, checkOutDate, Money(amountEur, currency, culture))
            .Paragraph("OnSiteRequestReceived_Action", builder.FormatInstant(confirmByUtc))
            .Button("OnSiteRequestReceived_Cta", confirmUrl)
            .LinkFallback("Booking_LinkFallback", confirmUrl)
            .Muted("OnSiteRequestReceived_NotConfirmedYet")
            .Muted("OnSiteRequestReceived_NotYou")
            .Build("OnSiteRequestReceived_Subject", propertyName);
    }

    public static EmailContent OnSiteRequestToHost(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        DateTime checkOutDate,
        int guests,
        decimal amountEur,
        DateTime answerByUtc,
        string requestsUrl,
        string currency = Casazen.Core.Services.StayCurrency.Default)
    {
        var builder = new EmailHtmlBuilder(culture);
        return builder
            .Paragraph(
                "OnSiteRequestToHost_Body",
                guestName,
                propertyName,
                checkInDate,
                checkOutDate,
                guests,
                Money(amountEur, currency, culture))
            .Paragraph("OnSiteRequestToHost_Action", builder.FormatInstant(answerByUtc))
            .Muted("OnSiteRequestToHost_NotConfirmedYet")
            .Button("OnSiteRequestToHost_Cta", requestsUrl)
            .LinkFallback("Booking_LinkFallback", requestsUrl)
            .Build("OnSiteRequestToHost_Subject", propertyName);
    }

    public static EmailContent OnSiteRequestDeclined(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        DateTime checkOutDate,
        string? hostMessage) =>
        new EmailHtmlBuilder(culture)
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph("OnSiteRequestDeclined_Body", propertyName, checkInDate, checkOutDate)
            .Quote("OnSiteRequestDeclined_MessageLabel", hostMessage)
            .Paragraph("OnSiteRequest_NoCharge")
            .Build("OnSiteRequestDeclined_Subject", propertyName);

    public static EmailContent OnSiteRequestExpired(
        CultureInfo culture,
        string guestName,
        string propertyName,
        DateTime checkInDate,
        DateTime checkOutDate) =>
        new EmailHtmlBuilder(culture)
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph("OnSiteRequestExpired_Body", propertyName, checkInDate, checkOutDate)
            .Paragraph("OnSiteRequest_NoCharge")
            .Build("OnSiteRequestExpired_Subject", propertyName);

    public static EmailContent GuestDeferredChargeFailed(
        CultureInfo culture,
        string guestName,
        BookingEmailSummary booking,
        string payUrl,
        DateTime? payByDay,
        BookingHostContact hostContact,
        GuestEmailBranding? branding = null,
        decimal balanceAfterDeposit = 0m)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var builder = new EmailHtmlBuilder(culture, branding)
            .Paragraph("Booking_Greeting", guestName)
            .Paragraph(
                "GuestDeferredChargeFailed_Body",
                Money(balanceAfterDeposit > 0m ? balanceAfterDeposit : booking.Total, booking.Currency, culture),
                booking.PropertyName,
                booking.CheckInDate,
                booking.CheckOutDate)
            .Paragraph(balanceAfterDeposit > 0m ? "GuestDeferredChargeFailed_ActionBalance" : "GuestDeferredChargeFailed_Action");
        if (payByDay is { } day)
            builder.Paragraph("GuestDeferredChargeFailed_Deadline", day);

        builder
            .Button("GuestDeferredChargeFailed_Cta", payUrl)
            .LinkFallback("Booking_LinkFallback", payUrl)
            .Muted("GuestDeferredChargeFailed_Personal")
            .Paragraph("Booking_Code", booking.BookingCode)
            .List(SummaryLines(booking, culture));
        return ContactHost(builder, hostContact).Build("GuestDeferredChargeFailed_Subject", booking.PropertyName);
    }

    /// <summary>
    /// "Paga più tardi": the deferred charge failed, to the host (BK-08, A3-14). <paramref name="guestAsked"/>: the guest
    /// got the link to pay (otherwise no charge could be attempted and the host must contact the guest).
    /// <paramref name="cancelOnDay"/>: the day of the automatic cancellation, when one applies.
    /// </summary>
    public static EmailContent HostDeferredChargeFailed(
        CultureInfo culture,
        string guestFullName,
        BookingEmailSummary booking,
        bool guestAsked,
        DateTime? cancelOnDay,
        string bookingUrl,
        decimal balanceAfterDeposit = 0m)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph(
                balanceAfterDeposit > 0m ? "HostDeferredChargeFailed_BodyBalance" : "HostDeferredChargeFailed_Body",
                Money(balanceAfterDeposit > 0m ? balanceAfterDeposit : booking.Total, booking.Currency, culture),
                guestFullName,
                booking.PropertyName,
                booking.CheckInDate,
                booking.CheckOutDate)
            .Paragraph(guestAsked ? "HostDeferredChargeFailed_GuestAsked" : "HostDeferredChargeFailed_ContactGuest");
        if (cancelOnDay is { } day)
            builder.Paragraph("HostDeferredChargeFailed_Cancellation", day);
        else
            builder.Paragraph("HostDeferredChargeFailed_NoCancellation");

        return builder
            .Paragraph("Booking_Code", booking.BookingCode)
            .Button("HostBookingConfirmed_Cta", bookingUrl)
            .LinkFallback("Booking_LinkFallback", bookingUrl)
            .Build("HostDeferredChargeFailed_Subject", booking.PropertyName, booking.CheckInDate);
    }

    public static EmailContent HostDeferredChargeCancelled(
        CultureInfo culture,
        string guestFullName,
        BookingEmailSummary booking,
        string bookingUrl,
        decimal retainedDeposit = 0m,
        decimal refundedDeposit = 0m)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("HostDeferredChargeCancelled_Body", guestFullName, booking.PropertyName, booking.CheckInDate, booking.CheckOutDate);
        if (retainedDeposit + refundedDeposit > 0m)
        {
            builder.Paragraph(
                "HostDeferredChargeCancelled_Deposit",
                Money(retainedDeposit, booking.Currency, culture),
                Money(refundedDeposit, booking.Currency, culture));
        }
        else
        {
            builder.Paragraph("HostDeferredChargeCancelled_Dates");
        }

        return builder
            .Paragraph("Booking_Code", booking.BookingCode)
            .Button("HostBookingConfirmed_Cta", bookingUrl)
            .LinkFallback("Booking_LinkFallback", bookingUrl)
            .Build("HostDeferredChargeCancelled_Subject", booking.PropertyName, booking.CheckInDate);
    }

    /// <summary>
    /// Lease with an extra-EU tenant (LT-07): the written communication to the public-security authority is due within
    /// 48 hours of the delivery of the property (art. 7 D.Lgs. 286/1998), to the landlord. Sent a few days before the
    /// delivery, at the delivery and on the last day. <paramref name="deliveryDateDeclared"/> false: the delivery date is
    /// the start date, the email says how to change it.
    /// </summary>
    public static EmailContent QuesturaCommunicationReminder(
        CultureInfo culture,
        string propertyName,
        DateTime deliveryDate,
        DateTime deadline,
        bool deliveryDateDeclared) =>
        QuesturaCommunication(
            culture, "QuesturaReminder_Body", "QuesturaReminder_Subject", propertyName, deliveryDate, deadline, deliveryDateDeclared);

    /// <summary>
    /// The 48 hours of the Questura communication have passed and the landlord has not declared it (LT-07), to the
    /// landlord. See <see cref="QuesturaCommunicationReminder"/>.
    /// </summary>
    public static EmailContent QuesturaCommunicationOverdue(
        CultureInfo culture,
        string propertyName,
        DateTime deliveryDate,
        DateTime deadline,
        bool deliveryDateDeclared) =>
        QuesturaCommunication(
            culture, "QuesturaOverdue_Body", "QuesturaOverdue_Subject", propertyName, deliveryDate, deadline, deliveryDateDeclared);

    private static EmailContent QuesturaCommunication(
        CultureInfo culture,
        string bodyKey,
        string subjectKey,
        string propertyName,
        DateTime deliveryDate,
        DateTime deadline,
        bool deliveryDateDeclared)
    {
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph(bodyKey, propertyName, deliveryDate, deadline);
        if (!deliveryDateDeclared)
            builder.Paragraph("Questura_DeliveryDateDefault");
        return builder
            .Paragraph("Questura_Channel")
            .Paragraph("Questura_MarkDone")
            .Build(subjectKey, propertyName, deadline);
    }

    private static IEnumerable<(string Key, object?[] Args)> SummaryLines(BookingEmailSummary booking, CultureInfo culture)
    {
        yield return ("Booking_Summary_Nights", [booking.Nights]);
        yield return ("Booking_Summary_Guests", [booking.Guests]);
        yield return ("Booking_Summary_Lodging", [Money(booking.Lodging, booking.Currency, culture)]);
        if (booking.CleaningFee > 0m)
            yield return ("Booking_Summary_Cleaning", [Money(booking.CleaningFee, booking.Currency, culture)]);
        if (booking.TouristTax > 0m)
            yield return ("Booking_Summary_TouristTax", [Money(booking.TouristTax, booking.Currency, culture)]);
        yield return ("Booking_Summary_Total", [Money(booking.Total, booking.Currency, culture)]);
    }

    private static EmailHtmlBuilder ContactHost(EmailHtmlBuilder builder, BookingHostContact contact)
    {
        if (string.IsNullOrWhiteSpace(contact.Email))
            return builder.Muted("Booking_ContactHostDirectly");

        return string.IsNullOrWhiteSpace(contact.Name)
            ? builder.Muted("Booking_ContactHostEmail", contact.Email.Trim())
            : builder.Muted("Booking_ContactHost", contact.Name.Trim(), contact.Email.Trim());
    }

    private static string DeferredKey(string prefix, DateTime? chargeDate) =>
        chargeDate is null ? $"{prefix}_Deferred" : $"{prefix}_DeferredOn";

    private static string Amount(decimal amountEur, CultureInfo culture) => amountEur.ToString("N2", culture);

    /// <summary>
    /// An amount of a booking as the guest or the host reads it, with its currency (CHF-MONEY): <c>1.262,00 €</c> in Italian and
    /// <c>€1,262.00</c> in English for the euro (as the texts have always written it), <c>CHF 1.262,00</c> and <c>CHF 1,262.00</c> for
    /// the franc. English is the only language that puts the euro in front of the number; Italian and the languages of the guest portal (German, French,
    /// Spanish) write it after it, with the separators of their own language (<c>1.262,00 €</c>, <c>1 262,00 €</c>), and the franc is written <c>CHF</c> in front of the number in
    /// every language. The texts of the booking emails carry no symbol of their own: the amount they are given has it.
    /// </summary>
    internal static string Money(decimal amount, string? currency, CultureInfo culture)
    {
        var number = amount.ToString("N2", culture);
        var code = Casazen.Core.Services.StayCurrency.Normalize(currency);
        if (code != Casazen.Core.Services.StayCurrency.Euro)
            return $"{code} {number}";

        return string.Equals(culture.TwoLetterISOLanguageName, "en", StringComparison.OrdinalIgnoreCase)
            ? $"€{number}"
            : $"{number} €";
    }
}

public enum BookingCancellationEmailCause
{
    Host,

    DeferredPaymentNotCompleted,

    Guest,
}

public enum BookingConfirmationKind
{
    PaidOnline,

    PaidOnlineLate,

    DeferredCharge,

    OnSite,
}

public sealed record BookingEmailSummary(
    string BookingCode,
    string PropertyName,
    DateTime CheckInDate,
    DateTime CheckOutDate,
    int Guests,
    decimal Lodging,
    decimal CleaningFee,
    decimal TouristTax,
    decimal Total,
    string Currency = Casazen.Core.Services.StayCurrency.Default)
{
    public int Nights => Math.Max(0, (CheckOutDate.Date - CheckInDate.Date).Days);
}

public sealed record BookingHostContact(string? Name, string? Email)
{
    public static BookingHostContact None { get; } = new(null, null);
}

public sealed record BookingCheckInNotice
{
    private BookingCheckInNotice()
    {
    }

    public string? LinkUrl { get; private init; }

    public DateTime? LinkExpiresAtUtc { get; private init; }

    public DateTime? LinkArrivesOn { get; private init; }

    public static BookingCheckInNotice WithLink(string linkUrl, DateTime expiresAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkUrl);
        return new BookingCheckInNotice { LinkUrl = linkUrl, LinkExpiresAtUtc = expiresAtUtc };
    }

    public static BookingCheckInNotice OnDay(DateTime day) => new() { LinkArrivesOn = day };

    public static BookingCheckInNotice RequestOnly { get; } = new();
}
