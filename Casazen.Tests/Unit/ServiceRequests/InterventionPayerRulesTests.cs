using System.Collections;
using System.Globalization;
using System.Resources;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Web.Resources;
using Xunit;

namespace Casazen.Tests.Unit.ServiceRequests;

public class InterventionPayerRulesTests
{
    [Theory]
    [InlineData(ServiceRequestStatus.Richiesto, true)]
    [InlineData(ServiceRequestStatus.PresoInCarico, true)]
    [InlineData(ServiceRequestStatus.InCorso, true)]
    [InlineData(ServiceRequestStatus.Completato, false)]
    [InlineData(ServiceRequestStatus.Pagato, false)]
    [InlineData(ServiceRequestStatus.Rifiutato, false)]
    [InlineData(ServiceRequestStatus.Annullato, false)]
    public void CanChange_OnlyBeforeTheWorkIsOver(ServiceRequestStatus status, bool expected) =>
        Assert.Equal(expected, InterventionPayerRules.CanChange(status));

    [Theory]
    [InlineData(ServiceRequestPayer.Agency, false, null)]
    [InlineData(ServiceRequestPayer.Owner, true, null)]
    [InlineData(ServiceRequestPayer.Owner, false, ServiceRequestInterventionErrors.PayerOwnerMissing)]
    [InlineData((ServiceRequestPayer)2, true, ServiceRequestInterventionErrors.PayerInvalid)]
    [InlineData((ServiceRequestPayer)9, true, ServiceRequestInterventionErrors.PayerInvalid)]
    public void RefusalOf_OnlyAgencyOrAnOwnerOfTheProperty_NeverTheGuest(ServiceRequestPayer payer, bool hasOwner, string? expected) =>
        Assert.Equal(expected, InterventionPayerRules.RefusalOf(payer, hasOwner));

    [Fact]
    public void Payer_IsOnlyAgencyOrOwner() =>
        Assert.Equal([ServiceRequestPayer.Agency, ServiceRequestPayer.Owner], Enum.GetValues<ServiceRequestPayer>());

    [Fact]
    public void ReassignRefusal_OnlyANewRequestWithoutBackups_ToAnotherSupplier()
    {
        var current = Guid.NewGuid();
        var other = Guid.NewGuid();

        Assert.Null(ServiceRequestReassignRules.RefusalOf(ServiceRequestStatus.Richiesto, null, current, other));
        Assert.Equal(
            ServiceRequestInterventionErrors.ReassignSameSupplier,
            ServiceRequestReassignRules.RefusalOf(ServiceRequestStatus.Richiesto, null, current, current));
        Assert.Equal(
            ServiceRequestInterventionErrors.ReassignNotAllowed,
            ServiceRequestReassignRules.RefusalOf(ServiceRequestStatus.Richiesto, Guid.NewGuid(), current, other));
        Assert.All(
            Enum.GetValues<ServiceRequestStatus>().Where(s => s != ServiceRequestStatus.Richiesto),
            status => Assert.Equal(
                ServiceRequestInterventionErrors.ReassignNotAllowed,
                ServiceRequestReassignRules.RefusalOf(status, null, current, other)));
    }

    [Fact]
    public void MessageKeys_EveryErrorAndTheRequiredPayer_ExistInItalianAndEnglish()
    {
        var italian = ReadEntries(CultureInfo.InvariantCulture);
        var english = ReadEntries(new CultureInfo("en"));
        var keys = ServiceRequestInterventionErrors.Codes.Select(ServiceRequestInterventionErrors.MessageKeyOf).Append("ServiceRequestPayerRequired").ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, key =>
        {
            Assert.True(italian.ContainsKey(key), $"{key} is missing from SharedResources.resx");
            Assert.True(english.ContainsKey(key), $"{key} is missing from SharedResources.en.resx");
            Assert.False(string.IsNullOrWhiteSpace(italian[key]), key);
            Assert.NotEqual(italian[key], english[key]);
        });
    }

    private static Dictionary<string, string> ReadEntries(CultureInfo culture)
    {
        var manager = new ResourceManager(typeof(SharedResources).FullName!, typeof(SharedResources).Assembly);
        var set = manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.NotNull(set);
        return set
            .Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => entry.Value as string ?? string.Empty, StringComparer.Ordinal);
    }
}
