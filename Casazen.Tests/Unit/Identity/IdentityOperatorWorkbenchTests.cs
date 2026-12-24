using System.Security.Cryptography;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Identity;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Identity;
using Casazen.Infrastructure.Identity.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Identity;

public sealed class IdentityOperatorWorkbenchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime StayStart = new(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Operator = "auth0|operator-workbench";

    private static readonly IdentityRegisterDocument SeenDocument =
        new("Mario", "Prova", new DateOnly(1988, 4, 12), "Italia", "Carta d'identità", "CA00000TEST", "Italia", "Comune di Test", new DateOnly(2031, 3, 31));

    [Fact]
    public async Task DecideAsync_NoOnlineCheckIn_ApprovedInPerson_RecordsTheDecisionAndSendsTheCode()
    {
        await using var world = World.Create();

        var result = await world.Workbench().DecideAsync(
            world.Scope, world.BookingId, new WorkbenchDecision(true, IdentityVerificationMethods.InPerson, "Documento originale visto all'arrivo", SeenDocument), Operator, Ct);

        Assert.Null(result.Error);
        Assert.Equal(BiometricOutcome.Accept, result.Outcome);
        Assert.Equal(AccessCodeDeliveryStatuses.Sent, result.AccessCode!.Status);
        Assert.Equal([AccessCodeReleaseChannels.Email], result.AccessCode.Channels);

        var log = Assert.Single(await world.Db.BiometricVerificationLogs.ToListAsync());
        Assert.Equal((VerificationMethod.Operator, BiometricOutcome.Accept, Operator), (log.Method, log.Outcome, log.OperatorUserId));

        var page = await world.Register().ListAsync(world.Scope, Query(), Ct);
        Assert.True(page.Chain.Intact);
        Assert.Equal([IdentityRegisterActions.Approved, IdentityRegisterActions.AccessCodeSent], page.Items.OrderBy(i => i.Sequence).Select(i => i.Action));
        var approved = page.Items.Single(i => i.Action == IdentityRegisterActions.Approved);
        Assert.Equal(IdentityVerificationMethods.InPerson, approved.Method);
        Assert.Equal("Documento originale visto all'arrivo", approved.Payload!.Note);
        Assert.Equal("CA00000TEST", approved.Payload.Document!.DocumentNumber);
        Assert.True(approved.PayloadIntact);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task GetCaseAsync_TheDocumentWasCompared_SaysHowItComparedOnlyForTheHeadOfTheStay(int guestPosition, bool shown)
    {
        await using var world = World.Create();
        var check = new DocumentCheck(true, true, false, true, true, false, null, false);
        world.Db.GuestCheckInSessions.Add(new GuestCheckInSession
        {
            OrgId = world.Scope.OrgId,
            BookingId = world.BookingId,
            TokenHash = "TEST",
            CreatedAt = Now.UtcDateTime,
            DocumentCheckJson = JsonSerializer.Serialize(new StoredDocumentCheck(check, "", Now.UtcDateTime, VerifyingGuestPosition: guestPosition), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        });
        await world.Db.SaveChangesAsync();

        var found = await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct);

        Assert.Equal(shown ? check : null, found!.DocumentCheck);
    }

    private static readonly DocumentReadingEvidence ReadOnTheDocument =
        new("MARIO", "PROVA", new DateOnly(1980, 5, 4), "CA00000TEST", "ITA", new DateOnly(2031, 5, 4));

    private static async Task<Guid> ComparedSessionAsync(World world, bool mrzRead = true)
    {
        var session = new GuestCheckInSession
        {
            OrgId = world.Scope.OrgId,
            BookingId = world.BookingId,
            TokenHash = "TEST",
            CreatedAt = Now.UtcDateTime,
            DocumentCheckJson = JsonSerializer.Serialize(
                new StoredDocumentCheck(new DocumentCheck(mrzRead, true, false, true, true, false, null, false), "", Now.UtcDateTime), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        };
        world.Db.GuestCheckInSessions.Add(session);
        await world.Db.SaveChangesAsync();
        return session.Id;
    }

    [Fact]
    public async Task GetCaseAsync_TheValuesReadAreKept_ShowsThem_NeverAmongThePictures_AndDeletesThemAtTheDecision()
    {
        await using var world = World.Create();
        var sessionId = await ComparedSessionAsync(world);
        await world.Store().KeepReadingAsync(world.OrgId, world.BookingId, sessionId, null, ReadOnTheDocument with { DocumentNumber = "OLD" }, Ct);
        await world.Store().KeepReadingAsync(world.OrgId, world.BookingId, sessionId, null, ReadOnTheDocument, Ct);

        var item = await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct);
        await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct);

        Assert.Equal(ReadOnTheDocument, item!.Reading);
        Assert.Empty(item.Evidence);
        Assert.Empty(await world.Workbench().LiveEvidenceAsync(world.OrgId, world.BookingId, Ct));
        var stored = Assert.Single(world.Storage.Objects.Values);
        Assert.DoesNotContain("CA00000TEST", System.Text.Encoding.UTF8.GetString(stored), StringComparison.Ordinal);
        var row = await world.Db.IdentityReviewEvidences.SingleAsync(e => e.DeletedAt == null);
        Assert.Null(row.ContentSha256);
        Assert.Null(await world.Store().ReadAsync(world.Scope, world.BookingId, row.Id, Operator, Ct));
        Assert.Equal(1, await world.Db.OrgActivityEntries.CountAsync(e => e.Type == OrgActivityType.IdentityEvidenceViewed && e.ActorUserId == Operator));

        world.Clock.Advance(TimeSpan.FromHours(2));
        await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct);
        Assert.Equal(2, await world.Db.OrgActivityEntries.CountAsync(e => e.Type == OrgActivityType.IdentityEvidenceViewed));

        await world.Workbench().DecideAsync(
            world.Scope, world.BookingId, new WorkbenchDecision(false, IdentityVerificationMethods.OnlineReview, "Dati diversi", null), Operator, Ct);
        Assert.Empty(world.Storage.Objects);
        Assert.Null((await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct))!.Reading);
    }

    [Fact]
    public async Task GetCaseAsync_TheReadingIsOfAnotherSessionOrTheLastPictureWasNotRead_ShowsNoValue()
    {
        await using var world = World.Create();
        var sessionId = await ComparedSessionAsync(world, mrzRead: false);
        await world.Store().KeepReadingAsync(world.OrgId, world.BookingId, sessionId, null, ReadOnTheDocument, Ct);
        Assert.Null((await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct))!.Reading);
        Assert.Null(await world.Store().ReadReadingAsync(world.Scope, world.BookingId, Guid.NewGuid(), Operator, Ct));
        Assert.Null(await world.Store().ReadReadingAsync(new HostScope(Guid.NewGuid()), world.BookingId, sessionId, Operator, Ct));

        world.Flags.Set(FeatureFlags.IdentityOperatorWorkbench, false);
        Assert.Null(await world.Store().ReadReadingAsync(world.Scope, world.BookingId, sessionId, Operator, Ct));
    }

    [Fact]
    public async Task DecideAsync_GuestWithoutEmailOrChat_IsApproved_AndTheOperatorReadsTheCodeOut()
    {
        await using var world = World.Create(guestEmail: "");

        var result = await world.Workbench().DecideAsync(
            world.Scope, world.BookingId, new WorkbenchDecision(true, IdentityVerificationMethods.Chat, "Foto del documento arrivata nella chat CasaZen", SeenDocument), Operator, Ct);
        var reveal = await world.Workbench().RevealAccessCodeAsync(world.Scope, world.BookingId, Operator, Ct);

        Assert.Equal(AccessCodeDeliveryStatuses.NoChannel, result.AccessCode!.Status);
        Assert.Equal((AccessCodeDeliveryStatuses.Sent, "4819"), (reveal.Status, reveal.Code));
        world.Codes.Verify(c => c.RecordReleaseAsync(world.BookingId, AccessCodeReleaseChannels.OperatorShown, It.IsAny<CancellationToken>()), Times.Once);
        var actions = (await world.Register().ListAsync(world.Scope, Query(), Ct)).Items.Select(i => i.Action).ToList();
        Assert.Contains(IdentityRegisterActions.AccessCodeShown, actions);
        Assert.DoesNotContain(IdentityRegisterActions.AccessCodeSent, actions);
    }

    [Theory]
    [InlineData("in_person", "", true, WorkbenchErrors.NoteRequired)]
    [InlineData("in_person", "ok", true, WorkbenchErrors.NoteRequired)]
    [InlineData("in_person", "Visto all'arrivo", false, WorkbenchErrors.DocumentRequired)]
    [InlineData("automatic", "Visto all'arrivo", true, WorkbenchErrors.MethodInvalid)]
    [InlineData("telepathy", "Visto all'arrivo", true, WorkbenchErrors.MethodInvalid)]
    [InlineData("video_call", "Visto all'arrivo", true, WorkbenchErrors.MethodInvalid)]
    public async Task DecideAsync_AnIncompleteApproval_IsRefused_AndNothingIsRecorded(string method, string note, bool withDocument, string error)
    {
        await using var world = World.Create();

        var result = await world.Workbench().DecideAsync(
            world.Scope, world.BookingId, new WorkbenchDecision(true, method, note, withDocument ? SeenDocument : SeenDocument with { DocumentNumber = " " }), Operator, Ct);

        Assert.Equal(error, result.Error);
        Assert.Empty(await world.Db.BiometricVerificationLogs.ToListAsync());
        Assert.Empty(await world.Db.IdentityVerificationRegisterEntries.ToListAsync());
    }

    [Fact]
    public void Manual_OffersTheCasaZenChat_AndNoLongerAVideoCall()
    {
        Assert.Contains(IdentityVerificationMethods.Chat, IdentityVerificationMethods.Manual);
        Assert.DoesNotContain(IdentityVerificationMethods.VideoCall, IdentityVerificationMethods.Manual);
    }

    [Fact]
    public async Task MessageGuestAsync_TheGuestHasAChat_SendsTheTextAsTheOperator_AndTheRegisterKeepsTheChannelNotTheText()
    {
        await using var world = World.Create();
        var thread = MessageThreadKey.ForDirect(world.BookingId);
        world.Messages.Setup(m => m.ChooseChannelAsync(It.IsAny<HostScope>(), world.BookingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MessageContactOptions(MessageContactChannel.Direct, thread, null, true, false));
        world.Messages.Setup(m => m.ReplyAsync(It.IsAny<HostScope>(), thread, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<MessageOrigin>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MessageReplyResult(MessageContactChannel.Direct, thread, null, OtaMessageDeliveryState.Sent, false, null));

        var result = await world.Workbench().MessageGuestAsync(world.Scope, world.BookingId, "  Ciao Mario, mandaci una foto del documento qui in chat.  ", Operator, Ct);

        Assert.Null(result.Error);
        Assert.Equal([GuestChatDelivery.Chat], result.Channels);
        world.Messages.Verify(m => m.ReplyAsync(
            It.IsAny<HostScope>(), thread, "Ciao Mario, mandaci una foto del documento qui in chat.", It.IsAny<string?>(), Operator, MessageOrigin.Person, null, It.IsAny<CancellationToken>()), Times.Once);
        var entry = Assert.Single((await world.Register().ListAsync(world.Scope, Query(), Ct)).Items);
        Assert.Equal(IdentityRegisterActions.GuestMessaged, entry.Action);
        Assert.Equal([GuestChatDelivery.Chat], entry.Payload!.Channels);
        Assert.Null(entry.Payload.Note);
    }

    [Fact]
    public async Task MessageGuestAsync_NoChatAndNoWhatsApp_AnswersWithNoChannel_AndRecordsNothing()
    {
        await using var world = World.Create();

        var result = await world.Workbench().MessageGuestAsync(world.Scope, world.BookingId, "Ciao Mario", Operator, Ct);

        Assert.Null(result.Error);
        Assert.Empty(result.Channels);
        Assert.Empty(await world.Db.IdentityVerificationRegisterEntries.ToListAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task MessageGuestAsync_NoText_IsRefused_AndNothingLeaves(string? text)
    {
        await using var world = World.Create();

        var result = await world.Workbench().MessageGuestAsync(world.Scope, world.BookingId, text, Operator, Ct);

        Assert.Equal(WorkbenchErrors.MessageInvalid, result.Error);
        world.Messages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MessageGuestAsync_ATextLongerThanTheLimit_IsRefused()
    {
        await using var world = World.Create();

        var result = await world.Workbench().MessageGuestAsync(world.Scope, world.BookingId, new string('a', IdentityOperatorWorkbench.MessageMaxLength + 1), Operator, Ct);

        Assert.Equal(WorkbenchErrors.MessageInvalid, result.Error);
    }

    [Fact]
    public async Task MessageGuestAsync_ABookingOfAnotherOrganization_IsNotFound_AndNothingLeaves()
    {
        await using var world = World.Create();

        var result = await world.Workbench().MessageGuestAsync(new HostScope(Guid.NewGuid()), world.BookingId, "Ciao Mario", Operator, Ct);

        Assert.Equal(WorkbenchErrors.NotFound, result.Error);
        world.Messages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MessageGuestAsync_ACancelledStay_IsRefused()
    {
        await using var world = World.Create(status: BookingStatus.Cancelled);

        var result = await world.Workbench().MessageGuestAsync(world.Scope, world.BookingId, "Ciao Mario", Operator, Ct);

        Assert.Equal(WorkbenchErrors.StayNotActive, result.Error);
        world.Messages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DecideAsync_ARejection_NeedsNoDocument_AndSendsNoCode()
    {
        await using var world = World.Create();

        var result = await world.Workbench().DecideAsync(
            world.Scope, world.BookingId, new WorkbenchDecision(false, IdentityVerificationMethods.InPerson, "Il documento non corrisponde alla persona", null), Operator, Ct);

        Assert.Null(result.Error);
        Assert.Equal(BiometricOutcome.Reject, result.Outcome);
        Assert.Null(result.AccessCode);
        world.Codes.Verify(c => c.GetReleasableCodeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(IdentityRegisterActions.Rejected, Assert.Single(await world.Db.IdentityVerificationRegisterEntries.ToListAsync()).Action);
    }

    [Fact]
    public async Task DecideAsync_TwiceApproved_TheSecondIsRefused()
    {
        await using var world = World.Create();
        var decision = new WorkbenchDecision(true, IdentityVerificationMethods.InPerson, "Visto all'arrivo", SeenDocument, SendAccessCode: false);

        Assert.Null((await world.Workbench().DecideAsync(world.Scope, world.BookingId, decision, Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.AlreadyApproved, (await world.Workbench().DecideAsync(world.Scope, world.BookingId, decision, Operator, Ct)).Error);
    }

    [Theory]
    [InlineData(BookingStatus.Cancelled)]
    [InlineData(BookingStatus.CheckedOut)]
    public async Task DecideAsync_AStayThatIsNotActive_IsRefused(BookingStatus status)
    {
        await using var world = World.Create(status: status);

        var result = await world.Workbench().DecideAsync(
            world.Scope, world.BookingId, new WorkbenchDecision(true, IdentityVerificationMethods.InPerson, "Visto all'arrivo", SeenDocument), Operator, Ct);

        Assert.Equal(WorkbenchErrors.StayNotActive, result.Error);
    }

    [Fact]
    public async Task ReopenAsync_ARejection_ReturnsToBeVerified_IsRegistered_AndCanThenBeApproved()
    {
        await using var world = World.Create();
        world.AddHandedOffSession();
        var workbench = world.Workbench();
        Assert.Null((await workbench.DecideAsync(world.Scope, world.BookingId,
            new WorkbenchDecision(false, IdentityVerificationMethods.OnlineReview, "Foto illeggibile", null), Operator, Ct)).Error);
        Assert.Empty(await VerificationHandOff.PendingInScope(world.Db, world.Scope).ToListAsync());

        world.Clock.Advance(TimeSpan.FromMinutes(5));
        var reopened = await workbench.ReopenAsync(world.Scope, world.BookingId, "  L'ospite ha mandato su WhatsApp un documento leggibile ", Operator, Ct);

        Assert.Null(reopened.Error);
        var item = await workbench.GetCaseAsync(world.Scope, world.BookingId, Operator, Ct);
        Assert.Null(item!.Outcome);
        Assert.True(item.CanDecide);
        Assert.Contains(await VerificationHandOff.PendingInScope(world.Db, world.Scope).ToListAsync(), s => s.BookingId == world.BookingId);
        Assert.True(await VerificationHandOff.IsWithOperatorAsync(world.Db, world.BookingId, Ct));
        var entry = (await world.Db.IdentityVerificationRegisterEntries.OrderBy(e => e.Sequence).ToListAsync()).Last();
        Assert.Equal(IdentityRegisterActions.Reopened, entry.Action);
        Assert.Contains("mandato su WhatsApp un documento leggibile", entry.PayloadJson, StringComparison.Ordinal);

        world.Clock.Advance(TimeSpan.FromMinutes(5));
        var approved = await workbench.DecideAsync(world.Scope, world.BookingId,
            new WorkbenchDecision(true, IdentityVerificationMethods.WhatsApp, "Documento verificato su WhatsApp", SeenDocument, SendAccessCode: false), Operator, Ct);
        Assert.Null(approved.Error);
        Assert.Empty(await VerificationHandOff.PendingInScope(world.Db, world.Scope).ToListAsync());
        Assert.Equal(BiometricOutcome.Accept, (await workbench.GetCaseAsync(world.Scope, world.BookingId, Operator, Ct))!.Outcome);
    }

    [Fact]
    public async Task ReopenAsync_OnlyARejectionOfAnActiveStayWithAReason_IsReopened()
    {
        await using var world = World.Create();
        var workbench = world.Workbench();

        Assert.Equal(WorkbenchErrors.NotRejected, (await workbench.ReopenAsync(world.Scope, world.BookingId, "Riapro", Operator, Ct)).Error);
        Assert.Null((await workbench.DecideAsync(world.Scope, world.BookingId,
            new WorkbenchDecision(false, IdentityVerificationMethods.InPerson, "Non corrisponde", null), Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.NoteRequired, (await workbench.ReopenAsync(world.Scope, world.BookingId, " ", Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.NoteRequired, (await workbench.ReopenAsync(world.Scope, world.BookingId, new string('x', IdentityOperatorWorkbench.NoteMaxLength + 1), Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.NotFound, (await workbench.ReopenAsync(new HostScope(Guid.NewGuid()), world.BookingId, "Riapro", Operator, Ct)).Error);

        world.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null((await workbench.ReopenAsync(world.Scope, world.BookingId, "Riapro", Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.NotRejected, (await workbench.ReopenAsync(world.Scope, world.BookingId, "Riapro", Operator, Ct)).Error);

        world.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null((await workbench.DecideAsync(world.Scope, world.BookingId,
            new WorkbenchDecision(true, IdentityVerificationMethods.InPerson, "Visto all'arrivo", SeenDocument, SendAccessCode: false), Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.AlreadyApproved, (await workbench.ReopenAsync(world.Scope, world.BookingId, "Riapro", Operator, Ct)).Error);
        Assert.Equal(1, await world.Db.IdentityVerificationRegisterEntries.CountAsync(e => e.Action == IdentityRegisterActions.Reopened));
    }

    [Theory]
    [InlineData(BookingStatus.Cancelled)]
    [InlineData(BookingStatus.CheckedOut)]
    public async Task ReopenAsync_AStayThatNoLongerNeedsIt_IsRefused(BookingStatus status)
    {
        await using var world = World.Create();
        Assert.Null((await world.Workbench().DecideAsync(world.Scope, world.BookingId,
            new WorkbenchDecision(false, IdentityVerificationMethods.InPerson, "Non corrisponde", null), Operator, Ct)).Error);
        var booking = await world.Db.Bookings.SingleAsync(b => b.Id == world.BookingId);
        booking.Status = status;
        await world.Db.SaveChangesAsync();

        Assert.Equal(WorkbenchErrors.StayNotActive, (await world.Workbench().ReopenAsync(world.Scope, world.BookingId, "Riapro", Operator, Ct)).Error);
    }

    [Fact]
    public async Task Workbench_AnotherOrganization_SeesNothingAndDecidesNothing()
    {
        await using var world = World.Create();
        var outsider = new HostScope(Guid.NewGuid());

        Assert.Null(await world.Workbench().GetCaseAsync(outsider, world.BookingId, Operator, Ct));
        Assert.Equal(WorkbenchErrors.NotFound, (await world.Workbench().DecideAsync(
            outsider, world.BookingId, new WorkbenchDecision(true, IdentityVerificationMethods.InPerson, "Visto all'arrivo", SeenDocument), Operator, Ct)).Error);
        Assert.Equal(AccessCodeDeliveryStatuses.NotFound, (await world.Workbench().RevealAccessCodeAsync(outsider, world.BookingId, Operator, Ct)).Status);
        Assert.Empty((await world.Register().ListAsync(outsider, Query(), Ct)).Items);
    }

    [Fact]
    public async Task AddEvidenceAsync_APhotoFromWhatsApp_IsShownUntilTheDecision_AndTheRegisterKeepsItsHash()
    {
        await using var world = World.Create();
        var picture = Jpeg(seed: 3);

        var added = await world.Workbench().AddEvidenceAsync(world.Scope, world.BookingId, IdentityEvidenceKind.DocumentFront, IdentityEvidenceSources.WhatsApp, picture, Operator, Ct);

        Assert.Null(added.Error);
        var item = Assert.Single((await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct))!.Evidence);
        Assert.Equal((IdentityEvidenceKind.DocumentFront, IdentityEvidenceSources.WhatsApp), (item.Kind, item.Source));
        var hash = Convert.ToHexStringLower(SHA256.HashData(picture));
        Assert.Equal(hash, item.ContentSha256);
        Assert.Equal(picture, (await world.Store().ReadAsync(world.Scope, world.BookingId, item.Id, Operator, Ct))!.Bytes);

        await world.Workbench().DecideAsync(
            world.Scope, world.BookingId, new WorkbenchDecision(true, IdentityVerificationMethods.WhatsApp, "Foto del documento arrivata su WhatsApp", SeenDocument), Operator, Ct);

        Assert.Empty((await world.Workbench().GetCaseAsync(world.Scope, world.BookingId, Operator, Ct))!.Evidence);
        Assert.Empty(world.Storage.Objects);
        var approved = (await world.Register().ListAsync(world.Scope, Query(), Ct)).Items.Single(i => i.Action == IdentityRegisterActions.Approved);
        Assert.Equal(hash, Assert.Single(approved.Payload!.Evidence).Sha256);
    }

    [Fact]
    public async Task AddEvidenceAsync_RefusesWhatIsNotAPictureOrTheAutomaticKinds()
    {
        await using var world = World.Create();
        var workbench = world.Workbench();

        Assert.Equal(WorkbenchErrors.EvidenceType, (await workbench.AddEvidenceAsync(world.Scope, world.BookingId, IdentityEvidenceKind.Selfie, IdentityEvidenceSources.Operator, "not a picture"u8.ToArray(), Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.EvidenceInvalid, (await workbench.AddEvidenceAsync(world.Scope, world.BookingId, IdentityEvidenceKind.Frame, IdentityEvidenceSources.Operator, Jpeg(1), Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.EvidenceInvalid, (await workbench.AddEvidenceAsync(world.Scope, world.BookingId, IdentityEvidenceKind.Selfie, IdentityEvidenceSources.CheckIn, Jpeg(1), Operator, Ct)).Error);
        Assert.Equal(WorkbenchErrors.EvidenceTooLarge, (await workbench.AddEvidenceAsync(world.Scope, world.BookingId, IdentityEvidenceKind.Selfie, IdentityEvidenceSources.Operator, [], Operator, Ct)).Error);

        world.Flags.Set(FeatureFlags.IdentityOperatorWorkbench, false);
        Assert.Equal(WorkbenchErrors.Unavailable, (await world.Workbench().AddEvidenceAsync(world.Scope, world.BookingId, IdentityEvidenceKind.Selfie, IdentityEvidenceSources.Operator, Jpeg(1), Operator, Ct)).Error);
    }

    [Fact]
    public async Task Register_AnEntryChangedInTheDatabase_BreaksTheChainFromThatEntry()
    {
        await using var world = World.Create();
        var register = world.Register();
        foreach (var action in new[] { IdentityRegisterActions.NewPhotoRequested, IdentityRegisterActions.Approved, IdentityRegisterActions.AccessCodeSent })
            await register.AppendAsync(new IdentityRegisterAppend(world.OrgId, world.BookingId, world.PropertyId, action, null, Operator, IdentityRegisterPayload.Empty("Mario Prova"), Now.UtcDateTime), Ct);

        Assert.Equal(new IdentityRegisterChainCheck(true, 3, null), await register.VerifyChainAsync(world.OrgId, Ct));

        var second = await world.Db.IdentityVerificationRegisterEntries.SingleAsync(e => e.Sequence == 2);
        second.Action = IdentityRegisterActions.Rejected;
        await world.Db.SaveChangesAsync();

        Assert.Equal(new IdentityRegisterChainCheck(false, 3, 2), await register.VerifyChainAsync(world.OrgId, Ct));
    }

    [Fact]
    public async Task Register_AChangedPayload_IsShownAsNotIntact()
    {
        await using var world = World.Create();
        await world.Register().AppendAsync(new IdentityRegisterAppend(
            world.OrgId, world.BookingId, world.PropertyId, IdentityRegisterActions.Approved, IdentityVerificationMethods.InPerson, Operator,
            IdentityRegisterPayload.Empty("Mario Prova") with { Note = "Documento visto" }, Now.UtcDateTime), Ct);

        var entry = await world.Db.IdentityVerificationRegisterEntries.SingleAsync();
        entry.PayloadJson = entry.PayloadJson.Replace("Documento visto", "Mai visto", StringComparison.Ordinal);
        await world.Db.SaveChangesAsync();

        Assert.False(Assert.Single((await world.Register().ListAsync(world.Scope, Query(), Ct)).Items).PayloadIntact);
    }

    [Fact]
    public async Task Register_SequencesArePerOrganization()
    {
        await using var world = World.Create();
        var otherOrg = Guid.NewGuid();
        var register = world.Register();

        await register.AppendAsync(new IdentityRegisterAppend(world.OrgId, world.BookingId, world.PropertyId, IdentityRegisterActions.Approved, null, Operator, IdentityRegisterPayload.Empty(null), Now.UtcDateTime), Ct);
        await register.AppendAsync(new IdentityRegisterAppend(otherOrg, Guid.NewGuid(), Guid.NewGuid(), IdentityRegisterActions.Approved, null, Operator, IdentityRegisterPayload.Empty(null), Now.UtcDateTime), Ct);

        Assert.Equal([1L, 1L], await world.Db.IdentityVerificationRegisterEntries.OrderBy(e => e.OrgId == otherOrg).Select(e => e.Sequence).ToListAsync());
        Assert.Equal(1, (await register.VerifyChainAsync(otherOrg, Ct)).Entries);
    }

    [Fact]
    public void Csv_HasOneRowPerEntryAndStatesTheChain()
    {
        var row = new IdentityRegisterRow(
            Guid.NewGuid(), 7, Guid.NewGuid(), Guid.NewGuid(), "Casa TEST", IdentityRegisterActions.Approved, IdentityVerificationMethods.InPerson, Operator,
            Now.UtcDateTime, IdentityRegisterPayload.Empty("Mario Prova") with { Note = "=HYPERLINK(\"x\")", Document = SeenDocument }, new string('a', 64), true);

        var text = System.Text.Encoding.UTF8.GetString(IdentityRegisterCsv.Write(new IdentityRegisterPage([row], 1, 1, 1, new IdentityRegisterChainCheck(true, 7, null))));
        var lines = text.TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.StartsWith("sequence;recorded_at_utc", lines[0], StringComparison.Ordinal);
        Assert.Contains("CA00000TEST", lines[1], StringComparison.Ordinal);
        Assert.Contains("'=HYPERLINK", lines[1], StringComparison.Ordinal);
        Assert.Equal("chain_intact;yes;entries;7;first_broken_sequence;", lines[^1]);
    }

    private static IdentityRegisterQuery Query() => new(null, null, null, null, null, 1, IdentityRegisterQuery.MaxPageSize);

    private static byte[] Jpeg(int seed)
    {
        var bytes = new byte[512];
        new Random(seed).NextBytes(bytes);
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        return bytes;
    }

    private sealed class World : IAsyncDisposable
    {
        private World(AppDbContext db) => Db = db;

        public AppDbContext Db { get; }

        public Guid OrgId { get; } = Guid.NewGuid();

        public Guid PropertyId { get; } = Guid.NewGuid();

        public Guid BookingId { get; } = Guid.NewGuid();

        public HostScope Scope => new(OrgId);

        public FailingMemoryStorage Storage { get; } = new();

        public TestFeatureFlags Flags { get; } = new(FeatureFlags.IdentityOperatorWorkbench);

        public FakeTimeProvider Clock { get; } = new(Now);

        public Mock<IAccessCodeService> Codes { get; } = new();

        public Mock<IMessageReplyService> Messages { get; } = new();

        private IDataProtectionProvider DataProtection { get; } = new EphemeralDataProtectionProvider();

        public static World Create(string guestEmail = "mario@example.com", BookingStatus status = BookingStatus.Confirmed)
        {
            var world = new World(new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"workbench-{Guid.NewGuid()}").Options));
            var guest = new Guest { Id = Guid.NewGuid(), OrgId = world.OrgId, FirstName = "Mario", LastName = "Prova", Email = guestEmail };
            world.Db.Guests.Add(guest);
            world.Db.Properties.Add(new Property
            {
                Id = world.PropertyId,
                OrgId = world.OrgId,
                OwnerId = Operator,
                Name = "Casa Limoni TEST",
                Address = "Via Test 1",
                City = "Roma",
                PostalCode = "00100",
                Country = "IT",
                NightlyRate = 100m,
                MaxGuests = 4,
            });
            world.Db.Bookings.Add(new Booking
            {
                Id = world.BookingId,
                OrgId = world.OrgId,
                PropertyId = world.PropertyId,
                GuestId = guest.Id,
                CheckInDate = StayStart,
                CheckOutDate = StayStart.AddDays(3),
                Status = status,
                Source = BookingSource.Direct,
                NumberOfGuests = 1,
                TotalPrice = 300m,
            });
            world.Db.SaveChanges();
            world.Db.ChangeTracker.Clear();

            world.Codes.Setup(c => c.GetReleasableCodeAsync(world.BookingId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => world.Db.BiometricVerificationLogs.OrderByDescending(l => l.CreatedAt).Select(l => (BiometricOutcome?)l.Outcome).FirstOrDefault() == BiometricOutcome.Accept ? "4819" : null);
            return world;
        }

        public void AddHandedOffSession()
        {
            Db.GuestCheckInSessions.Add(new GuestCheckInSession
            {
                OrgId = OrgId,
                BookingId = BookingId,
                TokenHash = Guid.NewGuid().ToString("N"),
                Status = GuestCheckInSessionStatus.Completo,
                CreatedAt = Now.UtcDateTime.AddHours(-2),
                ExpiresAt = Now.UtcDateTime.AddDays(3),
                OperatorRequestedAt = Now.UtcDateTime.AddHours(-1),
                BiometricOutcome = BiometricOutcome.Escalate,
            });
            Db.SaveChanges();
            Db.ChangeTracker.Clear();
        }

        public IdentityReviewEvidenceStore Store() =>
            new(Db, Storage, DataProtection, Flags, Options.Create(new IdentityVerificationOptions()), Options.Create(new BiometricModelOptions()),
                new KeyedFaceDetector(), Clock, NullLogger<IdentityReviewEvidenceStore>.Instance, new ActivityLog(Db, Clock));

        public IdentityVerificationRegister Register() => new(Db, NullLogger<IdentityVerificationRegister>.Instance);

        public IdentityOperatorWorkbench Workbench()
        {
            var emails = new Mock<IEmailQueue>();
            emails.Setup(q => q.Enqueue(It.IsAny<string?>(), It.IsAny<EmailContent>(), It.IsAny<string>())).Returns(true);
            var languages = new Mock<IGuestEmailLanguageProvider>();
            languages.Setup(l => l.ForBookingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<System.Globalization.CultureInfo>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid _, System.Globalization.CultureInfo todays, string? _, CancellationToken _) => todays);
            var chats = new GuestChatDelivery(Db, Messages.Object, Flags, NullLogger<GuestChatDelivery>.Instance);
            var delivery = new VerifiedAccessCodeDelivery(
                Db, Codes.Object, emails.Object, languages.Object, chats, Register(), Clock, NullLogger<VerifiedAccessCodeDelivery>.Instance);
            return new IdentityOperatorWorkbench(
                Db, Store(), Register(), delivery, Mock.Of<IVerificationOperatorAlerts>(), Mock.Of<IDomainEventRecorder>(), Clock,
                NullLogger<IdentityOperatorWorkbench>.Instance, chats: chats);
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
