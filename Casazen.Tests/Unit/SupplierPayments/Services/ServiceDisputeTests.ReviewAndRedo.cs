using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public partial class ServiceDisputeTests
{
    private static async Task<World> AssessedLateAsync(ServiceDisputeAiAssessment assessment)
    {
        var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = assessment;
        await w.ReadyForTheAdminAsync();
        w.S.Clock.Advance(TimeSpan.FromHours(22));
        await w.Service.RunDisputesAsync();
        return w;
    }

    [Fact]
    public async Task Ai_DecisionAnnounced_StillAppliesWhenTheFlagIsTurnedOff()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa"]);
        await w.ReadyForTheAdminAsync();
        await w.Service.RunDisputesAsync();

        w.S.Flags.Set(FeatureFlags.ServiceDisputeAiTriage, false);
        w.S.Clock.Advance(TimeSpan.FromHours(4));
        var run = await w.Service.RunDisputesAsync();

        Assert.Equal(1, run.AiApplied);
        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeStatus.ResolvedForSupplier, dispute.Status);
        Assert.True(dispute.DecidedByAi);
    }

    [Fact]
    public async Task HumanReview_AsksForAPersonLateInTheDay_TheDayDoesNotCloseBeforeTheStaffsTime()
    {
        using var w = await AssessedLateAsync(new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa"]));
        var view = await w.Service.RequestHumanReviewAsPayerAsync(w.RequestId, w.S.HostOrgId);
        Assert.Equal(w.Now.AddHours(12), view.Ai!.ReviewDueAt);

        w.S.Clock.Advance(TimeSpan.FromHours(3));
        var run = await w.Service.RunDisputesAsync();

        Assert.Equal(0, run.ClosedForCustomer);
        Assert.Equal(ServiceDisputeStatus.AwaitingDecision, (await w.DisputeAsync()).Status);
        Assert.Empty(await w.RefundsAsync());
    }

    [Fact]
    public async Task HumanReview_NobodyDecidesInTime_TheAnnouncedAiDecisionStands()
    {
        using var w = await AssessedLateAsync(new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa"]));
        await w.Service.RequestHumanReviewAsPayerAsync(w.RequestId, w.S.HostOrgId);

        w.S.Clock.Advance(TimeSpan.FromHours(12));
        var run = await w.Service.RunDisputesAsync();

        Assert.Equal(1, run.ClosedForCustomer);
        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeStatus.ResolvedForSupplier, dispute.Status);
        Assert.True(dispute.DecidedByAi);
        Assert.Equal(SupplierPaymentService.DisputeCloseActor, dispute.ResolvedByUserId);
        Assert.Empty(await w.RefundsAsync());
    }

    [Fact]
    public async Task HumanReview_NobodyDecidesInTime_ForTheCustomer_RefundsWhatTheAiAnnounced()
    {
        using var w = await AssessedLateAsync(new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForCustomer, 1_500, 95, ["Voce non fatta"]));
        await w.Service.RequestHumanReviewAsSupplierAsync(w.RequestId, w.S.SupplierOrgId);

        w.S.Clock.Advance(TimeSpan.FromHours(12));
        await w.Service.RunDisputesAsync();

        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeStatus.ResolvedForCustomer, dispute.Status);
        Assert.Equal(1_500, dispute.DecidedRefundCents);
        Assert.Contains(await w.RefundsAsync(), r => r.AmountCents == 1_500);
    }

    [Fact]
    public async Task HumanReview_AskedByThePayer_TellsTheSupplierByEmailAndPush()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForCustomer, 1_000, 95, ["Voce non fatta"]);
        await w.ReadyForTheAdminAsync();
        await w.Service.RunDisputesAsync();

        await w.Service.RequestHumanReviewAsPayerAsync(w.RequestId, w.S.HostOrgId);

        Assert.Single(w.S.EmailsOf(EmailTemplates.Names.ServiceDisputeHumanReviewSupplier, "supplier@test.com"));
        Assert.Contains(w.S.Pushes, p => p.Payload.Type == PushTypes.ServiceDisputeHumanReview && p.Audience == PushAudience.SupplierOrg(w.S.SupplierOrgId));
    }

    [Fact]
    public async Task Ai_ReasonsInBothLanguages_ReachThePayer()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(
            ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa"], ReasonsEn: ["Checklist complete"]);
        await w.ReadyForTheAdminAsync();
        await w.Service.RunDisputesAsync();

        var payer = await w.Service.FindDisputeForPayerAsync(w.RequestId);

        Assert.Equal(["Lista completa"], payer!.Ai!.Reasons);
        Assert.Equal(["Checklist complete"], payer.Ai.ReasonsEn);
        Assert.Contains(w.S.Pushes, p => p.Payload.Type == PushTypes.ServiceDisputeAiDecision && p.Audience.Kind == PushAudienceKind.PropertyHosts);
    }

    [Fact]
    public async Task Reply_TellsTheHostByPush_WithTheRouteOfTheIntervention()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();

        await w.ReplyAsync();

        var push = Assert.Single(w.S.Pushes, p => p.Payload.Type == PushTypes.ServiceDisputeReplied);
        Assert.Equal(PushAudienceKind.PropertyHosts, push.Audience.Kind);
        Assert.Equal(PushRoutes.HostServiceRequest(w.RequestId), push.Payload.Route);
    }

    [Fact]
    public async Task Redo_ThePayerAcceptsTheOffer_TheSupplierIsTold_AndTheSameAnswerTwiceIsTheSame()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();
        await w.Service.ReplyToDisputeAsync(w.RequestId, w.S.SupplierOrgId, text: null, ServiceDisputeSupplierOffer.Redo);
        Assert.True((await w.Service.FindDisputeForPayerAsync(w.RequestId))!.CanAnswerRedo);

        var first = await w.Service.AnswerRedoAsync(w.RequestId, ServiceDisputeOpener.Host, w.S.HostOrgId, accept: true);
        var again = await w.Service.AnswerRedoAsync(w.RequestId, ServiceDisputeOpener.Host, w.S.HostOrgId, accept: true);

        Assert.Equal(ServiceDisputeRedoAnswer.Accepted, first.RedoAnswer);
        Assert.False(first.CanAnswerRedo);
        Assert.Equal(first.RedoAnsweredAt, again.RedoAnsweredAt);
        Assert.Single(w.S.EmailsOf(EmailTemplates.Names.ServiceDisputeRedoAnsweredSupplier, "supplier@test.com"));
        Assert.Single(w.S.Pushes, p => p.Payload.Type == PushTypes.ServiceDisputeRedoAnswered);
        var supplier = await w.Service.FindDisputeForSupplierAsync(w.RequestId, w.S.SupplierOrgId);
        Assert.Equal(ServiceDisputeRedoAnswer.Accepted, supplier!.RedoAnswer);
    }

    [Fact]
    public async Task Redo_AnsweredOnceCannotBeChanged()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();
        await w.Service.ReplyToDisputeAsync(w.RequestId, w.S.SupplierOrgId, text: null, ServiceDisputeSupplierOffer.Redo);
        await w.Service.AnswerRedoAsync(w.RequestId, ServiceDisputeOpener.Host, w.S.HostOrgId, accept: false);

        var refusal = await Assert.ThrowsAsync<DomainRuleException>(
            () => w.Service.AnswerRedoAsync(w.RequestId, ServiceDisputeOpener.Host, w.S.HostOrgId, accept: true));

        Assert.Equal(ServiceDisputeErrors.RedoNotOffered, refusal.Code);
        Assert.Equal(ServiceDisputeRedoAnswer.Declined, (await w.DisputeAsync()).RedoAnswer);
    }

    [Fact]
    public async Task Redo_WithoutTheOffer_IsRefused()
    {
        using var w = await WithEvidenceAsync();
        await w.ReadyForTheAdminAsync();

        var refusal = await Assert.ThrowsAsync<DomainRuleException>(
            () => w.Service.AnswerRedoAsync(w.RequestId, ServiceDisputeOpener.Host, w.S.HostOrgId, accept: true));

        Assert.Equal(ServiceDisputeErrors.RedoNotOffered, refusal.Code);
    }

    [Fact]
    public async Task Redo_ByAnotherHost_FindsNothing()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();
        await w.Service.ReplyToDisputeAsync(w.RequestId, w.S.SupplierOrgId, text: null, ServiceDisputeSupplierOffer.Redo);

        await Assert.ThrowsAnyAsync<Exception>(
            () => w.Service.AnswerRedoAsync(w.RequestId, ServiceDisputeOpener.Host, Guid.NewGuid(), accept: true));

        Assert.Equal(ServiceDisputeRedoAnswer.None, (await w.DisputeAsync()).RedoAnswer);
    }

    [Fact]
    public async Task Badges_AreReadOnlyForTheOwnersOfThePayment()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();

        var host = await w.Service.FindBadgesForHostAsync([w.RequestId], w.S.HostOrgId);
        var supplier = await w.Service.FindBadgesForSupplierAsync([w.RequestId], w.S.SupplierOrgId);
        var stranger = await w.Service.FindBadgesForHostAsync([w.RequestId], Guid.NewGuid());
        var otherSupplier = await w.Service.FindBadgesForSupplierAsync([w.RequestId], Guid.NewGuid());

        Assert.Equal(ServiceDisputeStatus.AwaitingSupplier, host[w.RequestId].Status);
        Assert.Equal(ServiceDisputeStatus.AwaitingSupplier, supplier[w.RequestId].Status);
        Assert.Empty(stranger);
        Assert.Empty(otherSupplier);
    }

    [Fact]
    public async Task AdminViews_WaitingForTheSupplier_IsItsOwnView_AndToDecideStartsAfterTheReply()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();

        var (waiting, _) = await w.Service.ListDisputesAsync(new AdminServiceDisputeQuery(null, null, false, 1, 20, AdminServiceDisputeView.AwaitingSupplier));
        var (toDecide, _) = await w.Service.ListDisputesAsync(new AdminServiceDisputeQuery(null, null, false, 1, 20, AdminServiceDisputeView.ToDecide));

        var row = Assert.Single(waiting);
        Assert.Empty(toDecide);
        Assert.Equal(ServiceRequestScenario.PropertyName, row.PropertyName);
        Assert.Equal(ServicePayerKind.Host, row.PayerKind);
        Assert.Equal("Casa Rossi", row.PayerName);
        Assert.Equal("EUR", row.Currency);
        Assert.Equal(new AdminServiceDisputeCounts(0, 0, 1, 1), await w.Service.CountDisputesAsync());

        await w.ReplyAsync();

        Assert.Equal(new AdminServiceDisputeCounts(1, 0, 1, 0), await w.Service.CountDisputesAsync());
    }

    [Fact]
    public async Task AdminViews_ARequestWithoutAProperty_ShowsItsPlace_InsteadOfAPropertyName()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();
        var request = await w.S.Db.ServiceRequests.SingleAsync(r => r.Id == w.RequestId);
        request.PropertyId = null;
        request.Location = "Piazza del Duomo, davanti alla fontana";
        await w.S.Db.SaveChangesAsync();

        var (waiting, _) = await w.Service.ListDisputesAsync(new AdminServiceDisputeQuery(null, null, false, 1, 20, AdminServiceDisputeView.AwaitingSupplier));

        var row = Assert.Single(waiting);
        Assert.Equal(((Guid?)null, (string?)null, "Piazza del Duomo, davanti alla fontana"), (row.PropertyId, row.PropertyName, row.Location));
    }

    [Fact]
    public async Task WorkProof_IsReadForThePayer_WithTheListAndThePhotos()
    {
        using var w = await WithEvidenceAsync();

        var proof = await w.Service.FindWorkProofAsync(w.RequestId);

        Assert.NotNull(proof);
        Assert.NotNull(proof.CompletedAt);
    }
}
