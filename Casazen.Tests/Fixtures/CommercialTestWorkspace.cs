using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Microsoft.Extensions.Configuration;

namespace Casazen.Tests;

/// <summary>A confirmed workspace for tests that exercise paid operations.</summary>
internal static class CommercialTestWorkspace
{
    public static IConfiguration Configuration { get; } = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CheckInIdentityVerification"] = "true",
            ["Features:Routines"] = "true",
            ["Features:MessageAssistant"] = "true",
            ["Features:CrmMarketing"] = "true",
            ["Features:FiscalDocumentIssuance"] = "true",
            ["Features:OctorateConnector"] = "true",
        })
        .Build();

    public static OrgEntity Create(Guid id, params string[] modules) =>
        Activate(new OrgEntity { Id = id, Slug = id.ToString("N") }, modules);

    public static OrgEntity Activate(OrgEntity org, params string[] modules)
    {
        org.PlanTier = PlanTier.Pro;
        org.CommercialPaymentConfirmed = true;
        org.SubscriptionStatus = SubscriptionStatus.Active;
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(modules);
        return org;
    }
}
