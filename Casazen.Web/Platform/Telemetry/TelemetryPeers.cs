namespace Casazen.Web.Platform.Telemetry;

/// <summary>The technical name of who the application talks to. An address never leaves: the ones of the portals and of the webhooks belong to the customers.</summary>
public static class TelemetryPeers
{
    public const string Other = "external";

    private static readonly (string Domain, string Name)[] Known =
    [
        ("deepseek.com", "deepseek"),
        ("anthropic.com", "anthropic"),
        ("openai.com", "openai"),
        ("stripe.com", "stripe"),
        ("resend.com", "resend"),
        ("auth0.com", "auth0"),
        ("octorate.com", "octorate"),
        ("openapi.com", "openapi"),
        ("openapi.it", "openapi"),
        ("supabase.co", "supabase"),
        ("vercel.com", "vercel"),
        ("googleapis.com", "google"),
        ("facebook.com", "meta"),
        ("expo.dev", "expo"),
        ("expo.host", "expo"),
        ("railway.internal", "railway-internal"),
        ("poliziadistato.it", "alloggiati"),
        ("agenziaentrate.gov.it", "agenzia-entrate"),
    ];

    public static string Of(string? host)
    {
        if (string.IsNullOrEmpty(host))
            return Other;

        foreach (var (domain, name) in Known)
        {
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase) || (host.EndsWith(domain, StringComparison.OrdinalIgnoreCase) && host[^(domain.Length + 1)] == '.'))
                return name;
        }

        return Other;
    }
}
