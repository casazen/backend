using System.Collections;
using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.SupplierPayments;
using Xunit;

namespace Casazen.Tests.Unit.SupplierPayments;

public class SupplierPaymentStandingTests
{
    private static readonly DateTime Due = new(2026, 12, 24, 11, 0, 0, DateTimeKind.Utc);

    private static readonly CultureInfo Italian = SupplierPaymentTodoTexts.CultureOf("it");

    [Theory]
    [InlineData(ServiceRequestStatus.InCorso, false, null, false, SupplierPaymentStanding.NotFinished)]
    [InlineData(ServiceRequestStatus.Annullato, false, null, false, SupplierPaymentStanding.NotFinished)]
    [InlineData(ServiceRequestStatus.Completato, false, null, false, SupplierPaymentStanding.ToPay)]
    [InlineData(ServiceRequestStatus.Completato, false, ServicePaymentStatus.Requested, false, SupplierPaymentStanding.ToPay)]
    [InlineData(ServiceRequestStatus.Completato, true, null, false, SupplierPaymentStanding.AmountToConfirm)]
    [InlineData(ServiceRequestStatus.Completato, false, ServicePaymentStatus.Processing, false, SupplierPaymentStanding.UnderWay)]
    [InlineData(ServiceRequestStatus.Completato, false, ServicePaymentStatus.Held, false, SupplierPaymentStanding.StartsByItself)]
    [InlineData(ServiceRequestStatus.Completato, false, ServicePaymentStatus.TransferFailed, false, SupplierPaymentStanding.StartsByItself)]
    [InlineData(ServiceRequestStatus.Completato, false, ServicePaymentStatus.Held, true, SupplierPaymentStanding.Disputed)]
    [InlineData(ServiceRequestStatus.Pagato, false, null, false, SupplierPaymentStanding.Paid)]
    [InlineData(ServiceRequestStatus.Pagato, true, ServicePaymentStatus.Paid, false, SupplierPaymentStanding.Paid)]
    [InlineData(ServiceRequestStatus.Completato, false, ServicePaymentStatus.Released, false, SupplierPaymentStanding.Paid)]
    [InlineData(ServiceRequestStatus.Pagato, false, ServicePaymentStatus.PartiallyRefunded, false, SupplierPaymentStanding.GivenBack)]
    public void Standing_SaysWhoHasToDoSomething(ServiceRequestStatus request, bool toConfirm, ServicePaymentStatus? payment, bool disputed, SupplierPaymentStanding expected) =>
        Assert.Equal(expected, SupplierPaymentStandings.Of(request, toConfirm, payment, disputed));

    // A new state of the payment must be placed by hand: «to pay» by mistake would ask for the same money twice.
    [Fact]
    public void Standing_ToPay_IsOnlyForThePaymentsNobodyMadeYet()
    {
        var toPay = Enum.GetValues<ServicePaymentStatus>().Where(status => SupplierPaymentStandings.Of(ServiceRequestStatus.Completato, false, status, false) == SupplierPaymentStanding.ToPay);

        Assert.Equal([ServicePaymentStatus.Requested, ServicePaymentStatus.Failed, ServicePaymentStatus.Canceled], toPay);
    }

    [Fact]
    public void Proof_OfACompleteJob_IsInOrder()
    {
        var proof = SupplierWorkProof.Of(Job());

        Assert.True(proof.IsInOrder);
        Assert.Equal("3 foto su 3, lista completa, finita in orario", SupplierPaymentTodoTexts.Proof(Case(Job()), Italian));
    }

    [Fact]
    public void Proof_SaysOnlyWhatIsNotInOrder()
    {
        var late = Job(before: 1, after: 0, openPoints: 2);
        late.CompletedAt = Due.AddMinutes(50);

        Assert.False(SupplierWorkProof.Of(late).IsInOrder);
        Assert.Equal("mancano 2 foto, lista non completa (5 punti su 7), finito 50 minuti dopo l’orario", SupplierPaymentTodoTexts.Proof(Case(late), Italian));
    }

    // The platform takes the end of a job only once its hour has passed, and many press it in the evening.
    [Fact]
    public void Proof_ClosedInTheEvening_LooksAtTheLastPhoto()
    {
        var job = Job();
        job.CompletedAt = Due.AddHours(8);

        Assert.True(SupplierWorkProof.Of(job).IsInOrder);
    }

    [Fact]
    public void Proof_WithoutPhotosAndWords_IsNeverInOrder()
    {
        var repair = new ServiceRequest { Category = ServiceCategories.Maintenance, Status = ServiceRequestStatus.Completato, ScheduledEndUtc = Due, CompletedAt = Due };
        Assert.False(SupplierWorkProof.Of(repair).IsInOrder);
        Assert.Equal("non ci sono foto né relazione", SupplierPaymentTodoTexts.Proof(Case(repair), Italian));

        repair.CompletionNotes = "Sostituita la guarnizione del rubinetto";
        Assert.True(SupplierWorkProof.Of(repair).IsInOrder);
        Assert.Equal("c’è la relazione, in orario", SupplierPaymentTodoTexts.Proof(Case(repair), Italian));
    }

    [Theory]
    [InlineData(8, "la pulizia dell’8 dicembre")]
    [InlineData(11, "la pulizia dell’11 dicembre")]
    [InlineData(24, "la pulizia del 24 dicembre")]
    public void Reason_WritesTheDayAsItIsSaid(int day, string expected) =>
        Assert.Contains($" per {expected}. ", SupplierPaymentTodoTexts.Of(Case(Job()) with { Day = new DateOnly(2026, 12, day) }, Italian), StringComparison.Ordinal);

    [Fact]
    public void Reason_FitsWhereItIsKept_WhateverTheSupplierIsCalled()
    {
        var reason = SupplierPaymentTodoTexts.Of(Case(Job(before: 0, after: 0, openPoints: 7)) with { SupplierName = new string('N', 500) }, Italian);

        Assert.True(reason.Length <= 500, $"{reason.Length} characters");
        Assert.EndsWith("Decidi tu se pagare.", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Texts_AreInBothLanguagesWithTheSameKeys()
    {
        var (italian, english) = (Texts(CultureInfo.InvariantCulture), Texts(CultureInfo.GetCultureInfo("en")));

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(ServiceCategories.All, category => Assert.Contains($"Work_{category}", italian.Keys));
    }

    private static Dictionary<string, string> Texts(CultureInfo culture) => SupplierPaymentTodoTexts.Resources.GetResourceSet(culture, true, false)!
        .Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    private static SupplierPaymentCase Case(ServiceRequest job) => new(
        job.Id, Guid.NewGuid(), Guid.NewGuid(), "Marco (TEST)", job.Category, new DateOnly(2026, 12, 24), 70m, "EUR", false, SupplierPaymentStanding.ToPay, SupplierWorkProof.Of(job));

    private static ServiceRequest Job(int before = 1, int after = 2, int openPoints = 0)
    {
        var list = ServiceRequestJson.ReadChecklist(WorkChecklist.FixedFor(ServiceCategories.Cleaning));
        return new ServiceRequest
        {
            Category = ServiceCategories.Cleaning,
            Status = ServiceRequestStatus.Completato,
            ScheduledStartUtc = Due.AddHours(-2),
            ScheduledEndUtc = Due,
            CompletedAt = Due,
            ChecklistJson = ServiceRequestJson.Serialize(list.Select((entry, i) => entry with { DoneAt = i < openPoints ? null : Due.AddHours(-1) })),
            WorkPhotosJson = ServiceRequestJson.Serialize(
                Enumerable.Repeat(WorkPhotoPhase.Before, before).Concat(Enumerable.Repeat(WorkPhotoPhase.After, after)).Select((phase, i) => new ServiceRequestPhoto(Guid.NewGuid(), $"foto/{i}.jpg", Due.AddMinutes(i - 90), phase))),
        };
    }
}
