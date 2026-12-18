using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Leases;
using Xunit;

namespace Casazen.Tests.Unit.Leases;

public sealed class LeaseTenantAreaRulesTests
{
    private static readonly LeaseStatus[] Hidden = [LeaseStatus.Draft];

    private static readonly LeaseStatus[] Shown =
    [
        LeaseStatus.AwaitingSignature,
        LeaseStatus.PartiallySigned,
        LeaseStatus.Signed,
        LeaseStatus.RegistrationPending,
        LeaseStatus.SentToProvider,
        LeaseStatus.Registered,
        LeaseStatus.Rejected,
    ];

    [Fact]
    public void EveryStatusIsDecided() =>
        Assert.Equal(Enum.GetValues<LeaseStatus>().Order(), Hidden.Concat(Shown).Order());

    [Fact]
    public void VisibleToTenant_HidesTheDraft() =>
        Assert.Empty(Kept(Hidden));

    [Fact]
    public void VisibleToTenant_KeepsEveryOtherStatus() =>
        Assert.Equal(Shown, Kept(Shown));

    [Theory]
    [InlineData(PartyRole.Tenant, false, " Tenant@Example.com ", true)]
    [InlineData(PartyRole.Tenant, true, "tenant@example.com", false)]
    [InlineData(PartyRole.Landlord, false, "tenant@example.com", false)]
    [InlineData(PartyRole.Tenant, false, "other@example.com", false)]
    public void IsTenantParty_IsATenantStillOnFile_WithTheSameAddress(PartyRole role, bool anonymized, string contactEmail, bool expected)
    {
        var party = new Party { Role = role, ContactEmail = contactEmail, AnonymizedAt = anonymized ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null };

        Assert.Equal(expected, LeaseTenantAreaRules.IsTenantParty(party, "tenant@example.com"));
    }

    [Fact]
    public void TenantCategories_OfferTheLockAndKeepTheBuilding()
    {
        Assert.Contains("Lock", LeaseMaintenanceRules.TenantCategories);
        Assert.Contains("Building", LeaseMaintenanceRules.TenantCategories);
        Assert.Equal(LeaseMaintenanceRules.TenantCategories.Count, LeaseMaintenanceRules.TenantCategories.Distinct().Count());
    }

    private static List<LeaseStatus> Kept(IEnumerable<LeaseStatus> statuses) =>
        statuses.Select(status => new LeaseContract { Status = status })
            .AsQueryable()
            .Where(LeaseTenantAreaRules.VisibleToTenant)
            .Select(lease => lease.Status)
            .ToList();
}
