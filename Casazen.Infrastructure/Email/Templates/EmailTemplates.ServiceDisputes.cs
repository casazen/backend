using System.Globalization;
using Casazen.Core.Entities.Enums;

namespace Casazen.Infrastructure.Email.Templates;

/// <summary>
/// The complaint about a job paid through CasaZen and its dispute (SP-15c-c, decision VT-D16): what the supplier, the payer and the admins are told
/// when a complaint is opened, answered, decided or taken back. The texts say only what is true (decision D24): they promise nothing about when a
/// refund reaches the payer's bank or when the funds reach the supplier's (that depends on the banks and on Stripe), and they never carry the words of
/// the parties — the payer's and the supplier's texts are read in the app, where they are protected. Values are HTML-encoded by
/// <see cref="EmailHtmlBuilder"/>.
/// </summary>
public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string ServiceCompletionReminder = "service-completion-reminder";
        public const string ServiceDisputeOpenedSupplier = "service-dispute-opened-supplier";
        public const string ServiceDisputeOpenedPayer = "service-dispute-opened-payer";
        public const string ServiceDisputeRepliedPayer = "service-dispute-replied-payer";
        public const string ServiceDisputeResolvedPayer = "service-dispute-resolved-payer";
        public const string ServiceDisputeResolvedSupplier = "service-dispute-resolved-supplier";
        public const string ServiceDisputeWithdrawnSupplier = "service-dispute-withdrawn-supplier";
        public const string ServiceDisputeAdminUpdate = "service-dispute-admin-update";
        public const string ServiceDisputeAdminAlert = "service-dispute-admin-alert";
        public const string ServiceDisputeAiDecisionPayer = "service-dispute-ai-decision-payer";
        public const string ServiceDisputeAiDecisionSupplier = "service-dispute-ai-decision-supplier";

        public const string ServiceDisputeRedoAnsweredSupplier = "service-dispute-redo-answered-supplier";

        public const string ServiceDisputeHumanReviewSupplier = "service-dispute-human-review-supplier";
    }

    public static string ServiceDisputeReasonLabel(CultureInfo culture, ServiceDisputeReason reason) =>
        EmailTexts.Get(
            reason switch
            {
                ServiceDisputeReason.NotDone => "ServiceDisputeReason_NotDone",
                ServiceDisputeReason.Incomplete => "ServiceDisputeReason_Incomplete",
                ServiceDisputeReason.PoorQuality => "ServiceDisputeReason_PoorQuality",
                ServiceDisputeReason.NotAsDescribed => "ServiceDisputeReason_NotAsDescribed",
                _ => "ServiceDisputeReason_Other",
            },
            culture);

    public static EmailContent ServiceCompletionReminder(CultureInfo culture, string service, DateTime due, string url)
    {
        var builder = new EmailHtmlBuilder(culture);
        return builder.Paragraph("CompletionReminder_Body", service, builder.FormatInstant(due))
            .Button("ServiceRequestDayBefore_Cta", url)
            .Build("CompletionReminder_Subject", service);
    }

    public static PushText ServiceCompletionReminderPush(CultureInfo culture, string service) =>
        Push(culture, "Push_CompletionReminder", service);

    public static EmailContent ServiceDisputeOpenedToSupplier(
        CultureInfo culture,
        string serviceName,
        ServiceDisputeReason reason,
        bool noShow,
        int netCents,
        DateTime replyDueUtc,
        string consoleUrl, string? currency = null)
    {
        var builder = new EmailHtmlBuilder(culture);
        var amount = FormatMoney(netCents, currency, culture);
        if (noShow)
            builder.Paragraph("ServiceDisputeOpenedSupplier_NoShowBody", serviceName, amount);
        else
            builder.Paragraph("ServiceDisputeOpenedSupplier_Body", serviceName, ServiceDisputeReasonLabel(culture, reason), amount);

        return builder
            .Paragraph("ServiceDisputeOpenedSupplier_Reply", builder.FormatInstant(replyDueUtc))
            .Button("ServiceDisputeOpenedSupplier_Cta", consoleUrl)
            .Muted("ServiceDisputeOpenedSupplier_Hint")
            .Build("ServiceDisputeOpenedSupplier_Subject", builder.FormatInstant(replyDueUtc));
    }

    public static EmailContent ServiceDisputeOpenedToPayer(
        CultureInfo culture,
        string supplierName,
        string serviceName,
        bool byCasaZen,
        DateTime replyDueUtc,
        string? manageUrl)
    {
        var builder = new EmailHtmlBuilder(culture);
        builder.Paragraph(byCasaZen ? "ServiceDisputeOpenedPayer_NoShowBody" : "ServiceDisputeOpenedPayer_Body", serviceName, supplierName);
        builder.Paragraph("ServiceDisputeOpenedPayer_Reply", builder.FormatInstant(replyDueUtc));
        if (manageUrl is not null)
        {
            builder.Button("ServiceDisputeOpenedPayer_Cta", manageUrl)
                .LinkFallback("ServicePayment_LinkFallback", manageUrl);
        }

        return builder.Build("ServiceDisputeOpenedPayer_Subject", serviceName);
    }

    public static EmailContent ServiceDisputeRepliedToPayer(CultureInfo culture, string supplierName, string serviceName, string? manageUrl)
    {
        var builder = new EmailHtmlBuilder(culture).Paragraph("ServiceDisputeRepliedPayer_Body", supplierName, serviceName);
        if (manageUrl is not null)
            builder.Button("ServiceDisputeOpenedPayer_Cta", manageUrl);

        return builder.Build("ServiceDisputeRepliedPayer_Subject", serviceName);
    }

    public static EmailContent ServiceDisputeResolvedToPayer(
        CultureInfo culture,
        string supplierName,
        string serviceName,
        bool forCustomer,
        int refundCents, string? currency = null, string? pageUrl = null, bool noShow = false)
    {
        var builder = new EmailHtmlBuilder(culture);
        if (!forCustomer)
            builder.Paragraph("ServiceDisputeResolvedPayer_ForSupplier", serviceName, supplierName);
        else if (refundCents > 0)
            builder.Paragraph("ServiceDisputeResolvedPayer_ForCustomer", serviceName, supplierName, FormatMoney(refundCents, currency, culture)).Muted("ServiceDisputeResolvedPayer_Hint");
        else
            builder.Paragraph("ServiceDisputeResolvedPayer_ForCustomerNoRefund", serviceName, supplierName);

        if (forCustomer && noShow)
            builder.Paragraph("ServiceDisputeResolved_NoShow");
        if (!string.IsNullOrWhiteSpace(pageUrl))
            builder.Button("ServiceDisputeResolvedSupplier_Cta", pageUrl);
        return builder.Build("ServiceDisputeResolvedPayer_Subject", serviceName);
    }

    public static EmailContent ServiceDisputeResolvedToSupplier(
        CultureInfo culture,
        string serviceName,
        bool forCustomer,
        int netCents,
        int refundCents,
        int remainingCents,
        string consoleUrl, string? currency = null, bool noShow = false)
    {
        var builder = new EmailHtmlBuilder(culture);
        if (!forCustomer)
        {
            builder.Paragraph("ServiceDisputeResolvedSupplier_ForSupplier", serviceName, FormatMoney(netCents, currency, culture));
        }
        else
        {
            if (noShow)
                builder.Paragraph("ServiceDisputeResolved_NoShow").Paragraph("Completion_Ranking");
            builder.Paragraph("ServiceDisputeResolvedSupplier_ForCustomer", serviceName, FormatMoney(refundCents, currency, culture));
            builder.Paragraph(
                remainingCents > 0 ? "ServiceDisputeResolvedSupplier_Remaining" : "ServiceDisputeResolvedSupplier_NothingLeft",
                FormatMoney(remainingCents, currency, culture));
        }

        return builder
            .Button("ServiceDisputeResolvedSupplier_Cta", consoleUrl)
            .Build("ServiceDisputeResolvedSupplier_Subject", serviceName);
    }

    public static EmailContent ServiceDisputeWithdrawnToSupplier(CultureInfo culture, string serviceName, int netCents, string? currency = null) =>
        new EmailHtmlBuilder(culture)
            .Paragraph("ServiceDisputeWithdrawnSupplier_Body", serviceName, FormatMoney(netCents, currency, culture))
            .Build("ServiceDisputeWithdrawnSupplier_Subject", serviceName);

    public static EmailContent ServiceDisputeAdminUpdate(
        CultureInfo culture, string serviceName, string url, bool opened, bool forCustomer, int refund, string currency) =>
        new EmailHtmlBuilder(culture)
            .Paragraph(opened ? "ServiceDisputeUpdate_Opened" : forCustomer ? "ServiceDisputeUpdate_Customer" : "ServiceDisputeUpdate_Supplier",
                serviceName, FormatMoney(refund, currency, culture))
            .Button("ServiceDisputeResolvedSupplier_Cta", url)
            .Build(opened ? "ServiceDisputeUpdate_Subject" : "ServiceDisputeResolvedSupplier_Subject", serviceName);

    public static EmailContent ServiceDisputeAdminAlert(
        CultureInfo culture,
        Guid disputeId,
        Guid paymentId,
        Guid requestId,
        string supplierName,
        int amountCents,
        string? detail, string url, string? currency = null)
    {
        var lines = new List<(string Key, object?[] Args)>
        {
            ("ServicePaymentAlert_Supplier", [supplierName]),
            ("ServicePaymentAlert_Amount", [FormatMoney(amountCents, currency, culture)]),
            ("ServiceDisputeAlert_Dispute", [disputeId.ToString("D")]),
            ("ServicePaymentAlert_Payment", [paymentId.ToString("D")]),
            ("ServicePaymentAlert_Request", [requestId.ToString("D")]),
        };
        if (!string.IsNullOrWhiteSpace(detail))
            lines.Add(("ServicePaymentAlert_Detail", [detail]));

        return new EmailHtmlBuilder(culture)
            .Paragraph("ServiceDisputeAlert_Body")
            .List(lines)
            .Muted("ServiceDisputeAlert_Action")
            .Button("ServiceDisputeResolvedSupplier_Cta", url)
            .Build("ServiceDisputeAlert_Subject", supplierName);
    }

    // GDPR art. 22: the parties are told the AI decided and how to have a person decide instead, before the decision applies.
    public static EmailContent ServiceDisputeAiDecisionToPayer(
        CultureInfo culture,
        string supplierName,
        string serviceName,
        bool forCustomer,
        int refundCents,
        DateTime appliesAtUtc,
        string? manageUrl,
        string? currency = null)
    {
        var builder = new EmailHtmlBuilder(culture);
        if (forCustomer)
            builder.Paragraph("ServiceDisputeAiDecisionPayer_ForCustomer", serviceName, supplierName, FormatMoney(refundCents, currency, culture));
        else
            builder.Paragraph("ServiceDisputeAiDecisionPayer_ForSupplier", serviceName, supplierName);

        builder.Paragraph("ServiceDisputeAiDecision_Review", builder.FormatInstant(appliesAtUtc));
        if (manageUrl is not null)
            builder.Button("ServiceDisputeOpenedPayer_Cta", manageUrl);

        return builder.Build("ServiceDisputeAiDecision_Subject", serviceName);
    }

    public static EmailContent ServiceDisputeAiDecisionToSupplier(
        CultureInfo culture,
        string serviceName,
        bool forCustomer,
        int refundCents,
        DateTime appliesAtUtc,
        string requestUrl,
        string? currency = null)
    {
        var builder = new EmailHtmlBuilder(culture);
        if (forCustomer)
            builder.Paragraph("ServiceDisputeAiDecisionSupplier_ForCustomer", serviceName, FormatMoney(refundCents, currency, culture));
        else
            builder.Paragraph("ServiceDisputeAiDecisionSupplier_ForSupplier", serviceName);

        return builder
            .Paragraph("ServiceDisputeAiDecision_Review", builder.FormatInstant(appliesAtUtc))
            .Button("ServiceDisputeAiDecisionSupplier_Cta", requestUrl)
            .Build("ServiceDisputeAiDecision_Subject", serviceName);
    }

    public static EmailContent ServiceDisputeRedoAnsweredToSupplier(CultureInfo culture, string serviceName, bool accepted, string requestUrl) =>
        new EmailHtmlBuilder(culture)
            .Paragraph(accepted ? "ServiceDisputeRedoAnsweredSupplier_Accepted" : "ServiceDisputeRedoAnsweredSupplier_Declined", serviceName)
            .Button("ServiceDisputeRedoAnsweredSupplier_Cta", requestUrl)
            .Build("ServiceDisputeRedoAnsweredSupplier_Subject", serviceName);

    public static EmailContent ServiceDisputeHumanReviewToSupplier(CultureInfo culture, string serviceName, string requestUrl) =>
        new EmailHtmlBuilder(culture)
            .Paragraph("ServiceDisputeHumanReview_Supplier", serviceName)
            .Button("ServiceDisputeRedoAnsweredSupplier_Cta", requestUrl)
            .Build("ServiceDisputeAiDecision_Subject", serviceName);
}
