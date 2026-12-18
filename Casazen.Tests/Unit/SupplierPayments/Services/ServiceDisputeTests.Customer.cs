using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.SupplierPayments.Enums;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public partial class ServiceDisputeTests
{
    [Fact]
    public async Task Customer_WithEvidence_AsksForTheRedo_AddsAPhoto_AndAcceptsTheSupplierComingBack()
    {
        var (s, request, credentials) = await BookedAndTakenAsync();
        using var scope = s;
        s.Flags.Set(FeatureFlags.ServiceDisputeEvidence, true);
        await s.CompleteAfterWorkAsync(request.Id, s.SupplierOrgId, new CompleteServiceRequestCommand());

        var reported = await s.Kit.Manager.ReportProblemAsync(credentials, "incomplete", CustomerWords, "redo");
        Assert.Equal(ServiceDisputeAsk.Redo, reported.Payment!.Dispute!.Details!.Ask);
        Assert.NotNull(reported.Payment.WorkProof);

        var withPhoto = await s.Kit.Manager.AddProblemPhotoAsync(credentials, new MemoryStream(ShowcaseTestImages.PhoneJpeg(6)));
        var photo = Assert.Single(withPhoto.Payment!.Dispute!.Details!.Photos!);
        var opened = await s.Kit.Manager.OpenProblemPhotoAsync(credentials, photo.Id);
        Assert.NotNull(opened);
        await opened.Content.DisposeAsync();
        Assert.Null(await s.Kit.Manager.OpenWorkPhotoAsync(credentials, Guid.NewGuid()));

        await s.Payments.ReplyToDisputeAsync(request.Id, s.SupplierOrgId, text: null, ServiceDisputeSupplierOffer.Redo);
        Assert.True((await s.Kit.Manager.LookupAsync(credentials)).Payment!.Dispute!.Details!.CanAnswerRedo);

        var answered = await s.Kit.Manager.AnswerRedoAsync(credentials, accept: true);

        Assert.Equal(ServiceDisputeRedoAnswer.Accepted, answered.Payment!.Dispute!.Details!.RedoAnswer);
        Assert.False(answered.Payment.Dispute.Details.CanAnswerRedo);
    }

    [Fact]
    public async Task Customer_AsksForAPerson_InsteadOfTheAiDecision()
    {
        var (s, request, credentials) = await BookedAndTakenAsync();
        using var scope = s;
        s.Flags.Set(FeatureFlags.ServiceDisputeEvidence, true);
        s.Flags.Set(FeatureFlags.ServiceDisputeAiTriage, true);
        await s.Kit.DisputeAiSettings.UpdateAsync(new ServiceDisputeAiPolicy(true, 90, 3_000), Admin);
        s.Kit.DisputeAssessor.Next = new ServiceDisputeAiAssessment(ServiceDisputeStatus.ResolvedForSupplier, null, 95, ["Lista completa"]);
        await s.CompleteAfterWorkAsync(request.Id, s.SupplierOrgId, new CompleteServiceRequestCommand());
        await s.Kit.Manager.ReportProblemAsync(credentials, "poor_quality", CustomerWords, "full_refund");
        await s.Payments.ReplyToDisputeAsync(request.Id, s.SupplierOrgId, SupplierWords);
        await s.Payments.RunDisputesAsync();
        Assert.True((await s.Kit.Manager.LookupAsync(credentials)).Payment!.Dispute!.Details!.CanRequestHumanReview);

        var reviewed = await s.Kit.Manager.RequestHumanReviewAsync(credentials);

        var details = reviewed.Payment!.Dispute!.Details!;
        Assert.Equal(ServiceDisputeParty.Payer, details.Ai!.HumanReviewRequestedBy);
        Assert.False(details.CanRequestHumanReview);
    }

    [Fact]
    public async Task Customer_WithTheWrongAddress_CannotAddPhotosNorAnswer()
    {
        var (s, request, credentials) = await BookedAndTakenAsync();
        using var scope = s;
        s.Flags.Set(FeatureFlags.ServiceDisputeEvidence, true);
        await s.CompleteAfterWorkAsync(request.Id, s.SupplierOrgId, new CompleteServiceRequestCommand());
        await s.Kit.Manager.ReportProblemAsync(credentials, "incomplete", CustomerWords, "redo");
        var stranger = credentials with { Email = "stranger@example.com" };

        await Assert.ThrowsAnyAsync<Exception>(
            async () => await s.Kit.Manager.AddProblemPhotoAsync(stranger, new MemoryStream(ShowcaseTestImages.PhoneJpeg(6))));
        await Assert.ThrowsAnyAsync<Exception>(async () => await s.Kit.Manager.AnswerRedoAsync(stranger, accept: true));

        Assert.Empty((await s.Payments.FindDisputeForPayerAsync(request.Id))!.Photos ?? []);
    }
}
