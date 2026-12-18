using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public partial class ServiceDisputeTests
{
    private static async Task<World> WithEvidenceAsync(bool ai = false)
    {
        var w = await HeldAsync();
        w.S.Flags.Set(FeatureFlags.ServiceDisputeEvidence, true);
        w.S.Flags.Set(FeatureFlags.ServiceDisputeAiTriage, ai);
        return w;
    }

    private static Task<ServiceDisputePayerView> OpenAskingAsync(World w, ServiceDisputeAsk ask) =>
        w.Service.OpenDisputeAsync(new OpenServiceDisputeRequest(
            w.RequestId, ServiceDisputeOpener.Host, ServiceDisputeReason.Incomplete, CustomerWords, w.S.HostOrgId, "auth0|host-member", ask));

    private static async Task SetAiAsync(World w, bool auto = true, int threshold = 90, int? maxRefund = 3_000) =>
        await w.S.Kit.DisputeAiSettings.UpdateAsync(new ServiceDisputeAiPolicy(auto, threshold, maxRefund), Admin);

    [Fact]
    public async Task Open_WithEvidenceOn_RecordsWhatThePayerAsks()
    {
        using var w = await WithEvidenceAsync();

        var view = await OpenAskingAsync(w, ServiceDisputeAsk.PartialRefund);

        Assert.Equal(ServiceDisputeAsk.PartialRefund, view.Ask);
        Assert.Equal(ServiceDisputeAsk.PartialRefund, (await w.DisputeAsync()).CustomerAsk);
        Assert.True(view.CanAddPhotos);
    }

    [Fact]
    public async Task Open_WithEvidenceOff_IgnoresTheAsk_AndOffersNoPhotos()
    {
        using var w = await HeldAsync();

        var view = await OpenAskingAsync(w, ServiceDisputeAsk.FullRefund);

        Assert.Null(view.Ask);
        Assert.False(view.CanAddPhotos);
    }

    [Fact]
    public async Task Open_WithEvidenceOn_TellsTheSupplierByPush()
    {
        using var w = await WithEvidenceAsync();

        await w.OpenAsync();

        var push = Assert.Single(w.S.Pushes, p => p.Payload.Type == PushTypes.ServiceDisputeOpened);
        Assert.Equal(PushRoutes.SupplierRequest(w.RequestId), push.Payload.Route);
        Assert.DoesNotContain("sporco", push.Payload.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reply_WithTheRedoOffer_NeedsNoWords_AndThePayerSeesTheOffer()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();

        var reply = await w.Service.ReplyToDisputeAsync(w.RequestId, w.S.SupplierOrgId, text: null, ServiceDisputeSupplierOffer.Redo);

        Assert.Equal(ServiceDisputeSupplierOffer.Redo, reply.SupplierOffer);
        Assert.False(reply.CanReply);
        Assert.Equal(ServiceDisputeStatus.AwaitingDecision, reply.Status);
        var payer = await w.Service.FindDisputeForPayerAsync(w.RequestId);
        Assert.Equal(ServiceDisputeSupplierOffer.Redo, payer!.SupplierOffer);
        Assert.True(payer.SupplierReplied);
    }

    [Fact]
    public async Task Reply_WithEvidenceOff_StillNeedsTheSuppliersWords()
    {
        using var w = await HeldAsync();
        await w.OpenAsync();

        var refusal = await Assert.ThrowsAsync<DomainRuleException>(
            () => w.Service.ReplyToDisputeAsync(w.RequestId, w.S.SupplierOrgId, text: null, ServiceDisputeSupplierOffer.Redo));

        Assert.Equal(ServiceDisputeErrors.Invalid, refusal.Code);
    }

    [Fact]
    public async Task Reply_IsShownToThePayer()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();
        await w.ReplyAsync();

        var payer = await w.Service.FindDisputeForPayerAsync(w.RequestId);

        Assert.Equal(SupplierWords, payer!.SupplierReply);
    }

    [Fact]
    public async Task Photos_EachSideAddsUpToThree_AndBothSidesSeeThem()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();
        var evidence = w.S.Kit.DisputeEvidence;

        for (var i = 0; i < ServiceDisputeEvidence.MaxPhotosPerSide; i++)
            await evidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Payer, w.S.HostOrgId, new MemoryStream(ShowcaseTestImages.PhoneJpeg(i + 2)));
        var full = await Assert.ThrowsAsync<DomainRuleException>(
            () => evidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Payer, w.S.HostOrgId, new MemoryStream(ShowcaseTestImages.PhoneJpeg(7))));
        Assert.Equal(ServiceDisputeErrors.PhotosFull, full.Code);

        var photos = await evidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Supplier, w.S.SupplierOrgId, new MemoryStream(ShowcaseTestImages.PhoneJpeg(6)));
        Assert.Equal(3, photos.Count(p => p.Side == ServiceDisputeParty.Payer));
        Assert.Single(photos, p => p.Side == ServiceDisputeParty.Supplier);

        var supplierView = await w.Service.FindDisputeForSupplierAsync(w.RequestId, w.S.SupplierOrgId);
        Assert.Equal(4, supplierView!.Photos!.Count);
        var payerPhoto = photos.First(p => p.Side == ServiceDisputeParty.Payer);
        await using var opened = (await evidence.OpenPhotoAsync(w.RequestId, ServiceDisputeParty.Supplier, w.S.SupplierOrgId, payerPhoto.Id))!.Content;
        Assert.True(opened.CanRead);
        Assert.False((await w.Service.FindDisputeForPayerAsync(w.RequestId))!.CanAddPhotos);
    }

    [Fact]
    public async Task Photos_TheSamePictureSentTwice_IsKeptOnce()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();
        var evidence = w.S.Kit.DisputeEvidence;

        await evidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Payer, w.S.HostOrgId, new MemoryStream(ShowcaseTestImages.PhoneJpeg(6)));
        var photos = await evidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Payer, w.S.HostOrgId, new MemoryStream(ShowcaseTestImages.PhoneJpeg(6)));
        var supplierPhotos = await evidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Supplier, w.S.SupplierOrgId, new MemoryStream(ShowcaseTestImages.PhoneJpeg(6)));

        Assert.Single(photos, p => p.Side == ServiceDisputeParty.Payer);
        Assert.Single(supplierPhotos, p => p.Side == ServiceDisputeParty.Supplier);
    }

    [Fact]
    public async Task Photos_NotAnImage_IsRefused()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();

        var refusal = await Assert.ThrowsAsync<DomainRuleException>(
            () => w.S.Kit.DisputeEvidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Payer, w.S.HostOrgId, new MemoryStream("not an image"u8.ToArray())));

        Assert.Equal(ServiceDisputeErrors.PhotoInvalid, refusal.Code);
    }

    [Fact]
    public async Task Photos_OfAnotherHost_FindNoDispute()
    {
        using var w = await WithEvidenceAsync();
        await w.OpenAsync();

        await Assert.ThrowsAsync<NotFoundException>(
            () => w.S.Kit.DisputeEvidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Payer, Guid.NewGuid(), new MemoryStream(ShowcaseTestImages.PhoneJpeg(6))));
    }

    [Fact]
    public async Task Photos_AfterTheDecision_AreRefused()
    {
        using var w = await WithEvidenceAsync();
        await w.ReadyForTheAdminAsync();
        await w.ResolveAsync("for_supplier");

        var refusal = await Assert.ThrowsAsync<DomainConflictException>(
            () => w.S.Kit.DisputeEvidence.AddPhotoAsync(w.RequestId, ServiceDisputeParty.Payer, w.S.HostOrgId, new MemoryStream(ShowcaseTestImages.PhoneJpeg(6))));

        Assert.Equal(ServiceDisputeErrors.NotOpen, refusal.Code);
    }

    [Fact]
    public async Task Ai_AboveTheThreshold_DecidesForTheSupplier_AfterTheReviewTime()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa con gli orari", "Foto finali dopo l'avvio"]);
        await w.ReadyForTheAdminAsync();

        var first = await w.Service.RunDisputesAsync();

        Assert.Equal(1, first.AiAssessed);
        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeAiHold.None, dispute.AiHold);
        Assert.Equal(w.Now.AddHours(4), dispute.AiAppliesAt);
        var assessed = Assert.Single(w.S.Kit.DisputeAssessor.Cases);
        Assert.Equal(SupplierWords, assessed.SupplierReply);
        Assert.Single(w.S.EmailsOf(EmailTemplates.Names.ServiceDisputeAiDecisionPayer, "host@test.com"));
        Assert.Single(w.S.EmailsOf(EmailTemplates.Names.ServiceDisputeAiDecisionSupplier, "supplier@test.com"));
        Assert.Contains(w.S.Pushes, p => p.Payload.Type == PushTypes.ServiceDisputeAiDecision);

        var payer = await w.Service.FindDisputeForPayerAsync(w.RequestId);
        Assert.True(payer!.CanRequestHumanReview);
        Assert.Equal(ServiceDisputeStatus.ResolvedForSupplier, payer.Ai!.Outcome);

        w.S.Clock.Advance(TimeSpan.FromHours(4));
        var second = await w.Service.RunDisputesAsync();

        Assert.Equal(1, second.AiApplied);
        dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeStatus.ResolvedForSupplier, dispute.Status);
        Assert.True(dispute.DecidedByAi);
        Assert.Null(dispute.AiAppliesAt);
        Assert.Equal(SupplierPaymentService.DisputeAiActor, dispute.ResolvedByUserId);
        Assert.Equal(ServicePaymentStatus.Held, (await w.PaymentAsync()).Status);
        Assert.Contains(await w.S.Db.SupplierAdminAuditEntries.AsNoTracking().ToListAsync(), a => a.ActorUserId == SupplierPaymentService.DisputeAiActor);
    }

    [Fact]
    public async Task Ai_ForTheCustomer_WithinTheMaximum_RefundsWhatItDecided()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w, maxRefund: 3_000);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForCustomer, 2_000, 93, ["Due voci della lista non spuntate"]);
        await w.ReadyForTheAdminAsync();
        await w.Service.RunDisputesAsync();

        w.S.Clock.Advance(TimeSpan.FromHours(4));
        await w.Service.RunDisputesAsync();

        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeStatus.ResolvedForCustomer, dispute.Status);
        Assert.Equal(2_000, dispute.DecidedRefundCents);
        Assert.Contains(await w.RefundsAsync(), r => r.AmountCents == 2_000);
    }

    [Fact]
    public async Task Ai_RefundAboveTheMaximum_OnlyProposes()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w, maxRefund: 1_000);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForCustomer, 2_000, 97, ["Lavoro non fatto"]);
        await w.ReadyForTheAdminAsync();

        await w.Service.RunDisputesAsync();

        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeAiHold.RefundAboveMax, dispute.AiHold);
        Assert.Null(dispute.AiAppliesAt);
        Assert.Empty(w.S.EmailsOf(EmailTemplates.Names.ServiceDisputeAiDecisionPayer));
        Assert.Null((await w.Service.FindDisputeForPayerAsync(w.RequestId))!.Ai);
    }

    [Fact]
    public async Task Ai_BelowTheThreshold_LeavesItToTheStaff_WithTheProposalInView()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForCustomer, 1_500, 72, ["Le versioni non coincidono"]);
        await w.ReadyForTheAdminAsync();

        await w.Service.RunDisputesAsync();

        var detail = await w.Service.GetDisputeAsync((await w.DisputeAsync()).Id);
        Assert.Equal(ServiceDisputeAiHold.BelowThreshold, detail.Summary.Ai!.Hold);
        Assert.Equal(72, detail.Summary.Ai.Confidence);
        Assert.Equal(1_500, detail.Summary.Ai.RefundCents);
        Assert.Equal(["Le versioni non coincidono"], detail.Summary.Ai.Reasons);
        Assert.Contains(Casazen.Core.SupplierPayments.Contracts.ServiceDisputeCase.ReadCustomerText, detail.Summary.Ai.Read);
        Assert.NotNull(detail.WorkProof);

        var (toDecide, _) = await w.Service.ListDisputesAsync(new AdminServiceDisputeQuery(null, null, false, 1, 20, AdminServiceDisputeView.ToDecide));
        Assert.Single(toDecide);
        var counts = await w.Service.CountDisputesAsync();
        Assert.Equal(new AdminServiceDisputeCounts(1, 0, 1), counts);
    }

    [Fact]
    public async Task Ai_WithAutomaticOff_OnlyProposes()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w, auto: false);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 99, ["Tutto documentato"]);
        await w.ReadyForTheAdminAsync();

        await w.Service.RunDisputesAsync();

        Assert.Equal(ServiceDisputeAiHold.AutoOff, (await w.DisputeAsync()).AiHold);
    }

    [Fact]
    public async Task Ai_WithoutTheSuppliersReply_NeverDecidesAlone()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForCustomer, 1_000, 99, ["Nessuna risposta"]);
        await w.OpenAsync();
        w.S.Clock.Advance(TimeSpan.FromHours(6));

        await w.Service.RunDisputesAsync();

        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeAiHold.NoSupplierReply, dispute.AiHold);
        Assert.Null(dispute.AiAppliesAt);
    }

    [Fact]
    public async Task Ai_WithoutAProvider_IsMarkedUnavailable_AndTheStaffDecides()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        await w.ReadyForTheAdminAsync();

        await w.Service.RunDisputesAsync();

        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeAiHold.Unavailable, dispute.AiHold);
        Assert.Null(dispute.AiOutcome);
        Assert.NotNull(dispute.AiAssessedAt);
    }

    [Fact]
    public async Task Ai_WithTheFlagOff_ReadsNothing()
    {
        using var w = await WithEvidenceAsync(ai: false);
        await w.ReadyForTheAdminAsync();

        var run = await w.Service.RunDisputesAsync();

        Assert.Equal(0, run.AiAssessed);
        Assert.Empty(w.S.Kit.DisputeAssessor.Cases);
        Assert.Null((await w.DisputeAsync()).AiAssessedAt);
    }

    [Fact]
    public async Task HumanReview_AskedByThePayer_StopsTheAutomaticDecision_AndAlertsTheStaff()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa"]);
        await w.ReadyForTheAdminAsync();
        await w.Service.RunDisputesAsync();

        var view = await w.Service.RequestHumanReviewAsPayerAsync(w.RequestId, w.S.HostOrgId);

        Assert.False(view.CanRequestHumanReview);
        Assert.Equal(ServiceDisputeParty.Payer, view.Ai!.HumanReviewRequestedBy);
        Assert.Contains(w.S.EmailsOf(EmailTemplates.Names.ServiceDisputeAdminAlert), e => e.Content.HtmlBody.Contains("human_review", StringComparison.Ordinal));

        w.S.Clock.Advance(TimeSpan.FromHours(5));
        var run = await w.Service.RunDisputesAsync();

        Assert.Equal(0, run.AiApplied);
        var dispute = await w.DisputeAsync();
        Assert.Equal(ServiceDisputeStatus.AwaitingDecision, dispute.Status);
        Assert.Null(dispute.AiAppliesAt);

        await w.ResolveAsync("for_customer", refundCents: 1_000);
        Assert.False((await w.DisputeAsync()).DecidedByAi);
    }

    [Fact]
    public async Task HumanReview_AskedByTheSupplier_IsRecorded_AndTwiceIsTheSame()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForCustomer, 1_000, 95, ["Voce non fatta"]);
        await w.ReadyForTheAdminAsync();
        await w.Service.RunDisputesAsync();

        var first = await w.Service.RequestHumanReviewAsSupplierAsync(w.RequestId, w.S.SupplierOrgId);
        var again = await w.Service.RequestHumanReviewAsSupplierAsync(w.RequestId, w.S.SupplierOrgId);

        Assert.Equal(ServiceDisputeParty.Supplier, first.Ai!.HumanReviewRequestedBy);
        Assert.Equal(first.Ai.HumanReviewRequestedAt, again.Ai!.HumanReviewRequestedAt);
    }

    [Fact]
    public async Task HumanReview_WithoutAnAutomaticDecision_IsRefused()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await w.ReadyForTheAdminAsync();

        var refusal = await Assert.ThrowsAsync<DomainConflictException>(
            () => w.Service.RequestHumanReviewAsPayerAsync(w.RequestId, w.S.HostOrgId));

        Assert.Equal(ServiceDisputeErrors.ReviewNotAvailable, refusal.Code);
    }

    [Fact]
    public async Task AdminViews_SplitWhatAPersonDecides_FromWhatTheAiDecides()
    {
        using var w = await WithEvidenceAsync(ai: true);
        await SetAiAsync(w);
        w.S.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa"]);
        await w.ReadyForTheAdminAsync();
        await w.Service.RunDisputesAsync();

        var (toDecide, _) = await w.Service.ListDisputesAsync(new AdminServiceDisputeQuery(null, null, false, 1, 20, AdminServiceDisputeView.ToDecide));
        var (byAi, _) = await w.Service.ListDisputesAsync(new AdminServiceDisputeQuery(null, null, false, 1, 20, AdminServiceDisputeView.Ai));

        Assert.Empty(toDecide);
        var row = Assert.Single(byAi);
        Assert.Equal(95, row.Ai!.Confidence);
        Assert.Equal(new AdminServiceDisputeCounts(0, 1, 1), await w.Service.CountDisputesAsync());
    }

    [Fact]
    public async Task AiSettings_OutsideTheLimits_AreRefused()
    {
        using var w = await HeldAsync();

        var refusal = await Assert.ThrowsAsync<DomainRuleException>(
            () => w.S.Kit.DisputeAiSettings.UpdateAsync(new ServiceDisputeAiPolicy(true, 40, null), Admin));

        Assert.Equal(ServiceDisputeErrors.AiSettingsInvalid, refusal.Code);
        var settings = await w.S.Kit.DisputeAiSettings.GetAsync();
        Assert.Equal(ServiceDisputeAiPolicy.Default, settings.Policy);
        Assert.False(settings.ProviderConfigured);
    }
}
