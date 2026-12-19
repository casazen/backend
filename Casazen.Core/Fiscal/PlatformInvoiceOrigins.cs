namespace Casazen.Core.Fiscal;

public static class PlatformInvoiceOrigins
{
    public const string MetadataKey = "casazenCharge";

    public const string Subscription = "subscription";
    public const string AiCredit = "ai_credit";
    public const string SdiCredit = "sdi_credit";
    public const string SdiModule = "sdi_module";
    public const string Concordato = "concordato";
    public const string LeaseRegistration = "lease_registration";
    public const string Commission = "commission";
    public const string Manual = "manual";
    public const string Credit = "credit";
    public const string Charge = "charge";

    private static readonly HashSet<string> StripeTags = [AiCredit, SdiCredit, SdiModule, Concordato, LeaseRegistration];

    public static IReadOnlyList<string> All { get; } =
        [Subscription, AiCredit, SdiCredit, SdiModule, Concordato, LeaseRegistration, Commission, Manual, Credit, Charge];

    public static Dictionary<string, string> Tag(string origin, Guid orgId) => new()
    {
        [MetadataKey] = origin,
        ["orgId"] = orgId.ToString(),
    };

    // An untagged paid invoice outside a subscription is an older one-off charge: it is shown as such, never as a subscription.
    public static string FromStripe(string? invoiceTag, string? subscriptionTag, bool hasSubscription) =>
        Known(invoiceTag) ?? Known(subscriptionTag) ?? (hasSubscription ? Subscription : Charge);

    public static string Of(string? origin, string? automationKind) => origin ?? automationKind ?? Subscription;

    // The description of the line of the e-invoice: FatturaPA documents are in Italian.
    public static string InvoiceLine(string? origin) => origin switch
    {
        AiCredit => "Ricarica AI CasaZen",
        SdiCredit => "Ricarica documenti SDI CasaZen",
        SdiModule => "Modulo SDI e conservazione CasaZen",
        Concordato => "Servizio contratto a canone concordato CasaZen",
        LeaseRegistration => "Servizio registrazione contratto di locazione CasaZen",
        Charge => "Servizi CasaZen",
        _ => "Abbonamento CasaZen",
    };

    private static string? Known(string? tag) => tag is not null && StripeTags.Contains(tag) ? tag : null;
}
