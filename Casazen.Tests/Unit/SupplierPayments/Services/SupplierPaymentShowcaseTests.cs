using Casazen.Core.Exceptions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// A public showcase customer pays through a card authorization captured on acceptance.
/// An offline declaration cannot change that payment or replace it with a second charge.
/// </summary>
public class SupplierPaymentShowcaseTests
{
    private const string UserId = ServiceRequestScenario.SupplierUserId;

    private static readonly DateTime Created = new(2026, 10, 9, 8, 0, 0, DateTimeKind.Utc);

    // ─── The mode and the payment of a showcase request ───

    [Fact]
    public async Task Take_AShowcaseRequest_CapturesTheAuthorizedPayment()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.EnableBookingAsync();
        var (request, _) = await s.BookedAsync();
        Assert.Equal(ServicePaymentStatus.Authorized, Assert.Single(await s.PaymentsOfAsync(request.Id)).Status);

        var taken = await s.Service.TakeAsync(request.Id, s.SupplierOrgId, UserId);

        Assert.Equal(ServiceRequestPaymentMode.Online, taken.PaymentMode);
        Assert.Equal(ServiceRequestPaymentMode.Online, (await s.ReadAsync(request.Id)).PaymentMode);
        Assert.Equal(ServicePaymentStatus.Held, Assert.Single(await s.PaymentsOfAsync(request.Id)).Status);
        // The same supplier, flag and account: a request of a host is paid inside CasaZen (non-overlapping slot).
        Assert.Equal(ServiceRequestPaymentMode.Online, (await s.TakenAsync(ServiceRequestScenario.FridayAt14)).PaymentMode);
    }

    [Fact]
    public async Task AcceptProposal_AsTheCustomerOfAShowcaseRequest_CapturesTheCard()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.EnableBookingAsync();
        var (request, credentials) = await s.BookedForManagementAsync();
        s.Clock.Advance(TimeSpan.FromMinutes(20));
        await s.ProposeAsSupplierAsync(request.Id, ServiceRequestScenario.FridayAt14);
        s.Clock.Advance(TimeSpan.FromMinutes(40));

        await s.Kit.Manager.AcceptProposalAsync(credentials);

        // The customer's acceptance takes the request on the supplier's behalf (SP-11) and captures the authorized card.
        var saved = await s.ReadAsync(request.Id);
        Assert.Equal(ServiceRequestStatus.PresoInCarico, saved.Status);
        Assert.Equal(ServiceRequestPaymentMode.Online, saved.PaymentMode);
        Assert.Equal(ServicePaymentStatus.Held, Assert.Single(await s.PaymentsOfAsync(request.Id)).Status);
    }

    [Fact]
    public async Task Complete_AShowcaseRequest_CreatesNoSecondPaymentAndSendsNoLink()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.EnableBookingAsync();
        var (request, _) = await s.BookedAsync();
        await s.Service.TakeAsync(request.Id, s.SupplierOrgId, UserId);
        s.ForgetNotifications();

        var completed = await s.CompleteAfterWorkAsync(
            request.Id, s.SupplierOrgId, new CompleteServiceRequestCommand(FinalAmountCents: ServiceRequestScenario.ServicePriceCents));

        Assert.Equal(ServiceRequestStatus.Completato, completed.Status);
        Assert.Equal(ServiceRequestPaymentMode.Online, completed.PaymentMode);
        Assert.Equal(ServicePaymentStatus.Held, Assert.Single(await s.PaymentsOfAsync(request.Id)).Status);
        Assert.Empty(s.Gateway.Created);
        Assert.Empty(s.Emails.PaymentEmails());
    }

    [Fact]
    public async Task Complete_AShowcaseRequest_CannotChangeTheCapturedAmount()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.EnableBookingAsync();
        var (request, _) = await s.BookedAsync();
        await s.Service.TakeAsync(request.Id, s.SupplierOrgId, UserId);
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => s.CompleteAfterWorkAsync(
            request.Id, s.SupplierOrgId, new CompleteServiceRequestCommand(FinalAmountCents: ServiceRequestScenario.ServicePriceCents + 100)));
        Assert.Equal("service_payment_amount_locked", error.Code);
        Assert.Equal(ServicePaymentStatus.Held, Assert.Single(await s.PaymentsOfAsync(request.Id)).Status);
    }

    [Fact]
    public async Task RecordOffline_AShowcaseRequest_CannotBeRecordedOutsideCasaZen()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.EnableBookingAsync();
        var (request, _) = await s.BookedAsync();
        await s.Service.TakeAsync(request.Id, s.SupplierOrgId, UserId);
        await s.CompleteAfterWorkAsync(request.Id, s.SupplierOrgId);
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => s.Service.RecordOfflinePaymentAsync(request.Id, s.SupplierOrgId, UserId, reason: null));
        Assert.Equal(ServicePaymentErrors.OnlinePayment, error.Code);
        Assert.Equal(ServicePaymentStatus.Held, Assert.Single(await s.PaymentsOfAsync(request.Id)).Status);
    }

    [Fact]
    public async Task History_OfAShowcaseRequestRecordedAsPaid_CreditsThePaymentToTheSupplierAndTheFirstStepToTheCustomer()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.EnableBookingAsync();
        var (request, _) = await s.BookedAsync();
        await s.ChangeRequestAsync(request.Id, r =>
        {
            r.Status = ServiceRequestStatus.Pagato;
            r.TakenAt = r.CompletedAt = r.PaidAt = r.CreatedAt;
            r.PaidBy = ServiceRequestActorParty.Supplier;
        });

        var view = await s.Reader.GetAsync(request.Id, s.SupplierOrgId);

        var history = Assert.IsAssignableFrom<IReadOnlyList<ServiceRequestHistoryEntry>>(view!.History);
        Assert.Equal(ServiceRequestActorParty.Customer, history[0].Actor);
        Assert.Equal(ServiceRequestStatus.Pagato, history[^1].Status);
        Assert.Equal(ServiceRequestActorParty.Supplier, history[^1].Actor);
    }

    // ─── Who paid, in the history (the two records the two tasks added) ───

    [Theory]
    [InlineData(ServiceRequestActorParty.Host, null, ServiceRequestActorParty.Host)]
    [InlineData(ServiceRequestActorParty.Host, ServiceRequestActorParty.Supplier, ServiceRequestActorParty.Supplier)]
    [InlineData(ServiceRequestActorParty.Customer, null, ServiceRequestActorParty.Customer)]
    [InlineData(ServiceRequestActorParty.Customer, ServiceRequestActorParty.Supplier, ServiceRequestActorParty.Supplier)]
    public void History_ThePaymentIsCreditedToWhoRecordedIt_ElseToThePartyThatAsked(
        ServiceRequestActorParty requester,
        ServiceRequestActorParty? paidBy,
        ServiceRequestActorParty expectedPaymentActor)
    {
        var paid = Created.AddDays(3);

        var steps = ServiceRequestHistory.Build(
            new ServiceRequestMilestones(
                ServiceRequestStatus.Pagato,
                Created,
                paid,
                Created.AddHours(1),
                Created.AddDays(2),
                paid,
                null,
                PaidBy: paidBy,
                Requester: requester),
            takenByName: null);

        Assert.Equal(requester, steps[0].Actor);
        Assert.Equal(ServiceRequestStatus.Pagato, steps[^1].Status);
        Assert.Equal(expectedPaymentActor, steps[^1].Actor);
    }
}
