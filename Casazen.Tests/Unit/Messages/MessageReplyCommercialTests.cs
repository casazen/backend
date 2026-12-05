using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Messages;

public class MessageReplyCommercialTests : IAsyncLifetime
{
    private const string Key = "key-commercial-1";
    private const string GuestAddress = "giulia.bianchi@" + CampaignServiceTests.GuestDomain;

    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private MessageHubWorld _world = null!;

    public async Task InitializeAsync()
    {
        _world = await MessageHubTestKit.SeedAsync(_db);
        var org = await _db.Orgs.SingleAsync(o => o.Id == _world.Scope.OrgId);
        org.DisplayName = "Villa Aurora";
        org.LegalName = "Aurora Ospitalità S.r.l.";
        org.RegisteredOffice = "Via Roma 1, 55100 Lucca";
        org.ContactEmail = "titolare@aurora-host.it";
        await _db.SaveChangesAsync();
        await SetGuestEmailAsync(GuestAddress);
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private async Task SetGuestEmailAsync(string email)
    {
        var booking = await _db.Bookings.AsNoTracking().SingleAsync(b => b.Id == _world.GrantedDirectBooking.Id);
        var guest = await _db.Guests.SingleAsync(g => g.Id == booking.GuestId);
        guest.Email = email;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private SuppressionService Suppression() => new(_db, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>());

    private const string RelayDomain = "guest.portal-relay.it";

    private MessageReplyRig Rig(bool optOutConfigured = true) =>
        new(_db, unsubscribeLinks: optOutConfigured ? CampaignServiceTests.Links() : CampaignServiceTests.Links(secret: null),
            suppression: Suppression(), crm: new Casazen.Core.Options.CrmOptions { OtaForwardDomains = [RelayDomain] });

    private Task<MessageReplyResult> SendAsync(MessageReplyRig rig) =>
        rig.Service.StartConversationAsync(_world.Scope.OrgWide, _world.GrantedDirectBooking.Id, "Offerta di autunno per te", Key, null,
            MessageOrigin.Automation, MessagePurpose.Commercial);

    [Fact]
    public async Task StartConversation_ACommercialMessageOnTheGuestArea_GoesByEmail_WithTheSenderAndTheOptOut()
    {
        var rig = Rig();

        var result = await SendAsync(rig);

        Assert.Equal(MessageContactChannel.Email, result.Channel);
        Assert.Equal(OtaMessageDeliveryState.Sent, result.State);
        var mail = Assert.Single(rig.Emails.Sent);
        Assert.Equal(GuestAddress, mail.To);
        Assert.Contains("Offerta di autunno per te", mail.Content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Comunicazione commerciale di Aurora Ospitalità S.r.l. (Villa Aurora)", mail.Content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("messaggio promozionale", mail.Content.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("soggiorno", mail.Content.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MessageReplyService.CommercialIdempotencyKey(_world.Scope.OrgId, _world.GrantedDirectBooking.Id, Key), mail.Content.IdempotencyKey);
        Assert.DoesNotContain(_world.GrantedDirectBooking.Id.ToString("N"), mail.Content.IdempotencyKey!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Via Roma 1, 55100 Lucca", mail.Content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Annulla iscrizione", mail.Content.HtmlBody, StringComparison.Ordinal);
        Assert.Equal("Villa Aurora", mail.Content.FromName);
        Assert.Equal("titolare@aurora-host.it", mail.Content.ReplyTo);
        Assert.NotNull(mail.Content.Headers);
        Assert.Contains("List-Unsubscribe", mail.Content.Headers!.Keys);
        Assert.Equal("List-Unsubscribe=One-Click", mail.Content.Headers["List-Unsubscribe-Post"]);
        rig.Direct.VerifyNoOtherCalls();
        Assert.DoesNotContain(GuestAddress, rig.Log.AllOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartConversation_AServiceMessageOnTheGuestArea_StaysInTheConversation()
    {
        var rig = Rig();
        rig.Direct
            .Setup(g => g.ReplyAsAutomationAsync(_world.GrantedDirectBooking.Id, "Benvenuti", Key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SentGuestMessage(
                new GuestThreadMessage(Guid.NewGuid(), GuestMessageSender.Host, "Benvenuti", MessageHubTestKit.Now.UtcDateTime), false, false));

        await rig.Service.StartConversationAsync(_world.Scope.OrgWide, _world.GrantedDirectBooking.Id, "Benvenuti", Key, null,
            MessageOrigin.Automation, MessagePurpose.Service);

        Assert.Empty(rig.Emails.Sent);
        rig.Direct.Verify(g => g.ReplyAsAutomationAsync(_world.GrantedDirectBooking.Id, "Benvenuti", Key, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartConversation_ACommercialMessage_GoesByEmail_AlsoWhenTheGuestAreaChatIsClosed()
    {
        var booking = await _db.Bookings.SingleAsync(b => b.Id == _world.GrantedDirectBooking.Id);
        booking.CheckInDate = MessageHubTestKit.Now.UtcDateTime.AddDays(-40);
        booking.CheckOutDate = MessageHubTestKit.Now.UtcDateTime.AddDays(-30);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var rig = Rig();
        Assert.Equal(MessageContactOptions.ThreadClosedReason,
            (await rig.Service.ChooseChannelAsync(_world.Scope.OrgWide, _world.GrantedDirectBooking.Id)).Reason);

        var result = await SendAsync(rig);

        Assert.Equal(OtaMessageDeliveryState.Sent, result.State);
        Assert.Equal(GuestAddress, Assert.Single(rig.Emails.Sent).To);
    }

    [Fact]
    public async Task StartConversation_ACommercialMessageForAPortalBooking_IsRefused_BeforeTheChannelManagerIsAskedForTheContact()
    {
        var thread = await _db.OtaMessageThreads.SingleAsync(t => t.Id == _world.GrantedReservation.Id);
        thread.BookingId = null;
        var booking = await _db.Bookings.AsNoTracking().SingleAsync(b => b.Id == _world.GrantedChannelBooking.Id);
        (await _db.Guests.SingleAsync(g => g.Id == booking.GuestId)).Email = "jonas.berg@" + CampaignServiceTests.GuestDomain;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var rig = Rig();

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            rig.Service.StartConversationAsync(_world.Scope.OrgWide, _world.GrantedChannelBooking.Id, "Offerta", Key, null,
                MessageOrigin.Automation, MessagePurpose.Commercial));

        Assert.Equal(MessagePurposeRules.CampaignNeedsEmailCode, refused.Code);
        Assert.Empty(rig.Emails.Sent);
        rig.Client.VerifyNoOtherCalls();
        rig.Targets.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StartConversation_ACommercialMessage_WhenTheMarketingSettingsAllowNoEmail_IsRefused()
    {
        _db.Set<MarketingStudioSettings>().Add(new MarketingStudioSettings { OrgId = _world.Scope.OrgId, MonthlyEmailLimit = 0 });
        await _db.SaveChangesAsync();
        var rig = Rig();

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => SendAsync(rig));

        Assert.Equal(MessagePurposeRules.CampaignEmailOffCode, refused.Code);
        Assert.Empty(rig.Emails.Sent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("guest@example.com")]
    [InlineData("guest@stay.test")]
    [InlineData("x12345@" + RelayDomain)]
    public async Task StartConversation_ACommercialMessageForAGuestWithoutADeliverableEmail_IsRefused(string email)
    {
        await SetGuestEmailAsync(email);
        var rig = Rig();

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => SendAsync(rig));

        Assert.Equal(MessagePurposeRules.CampaignNeedsEmailCode, refused.Code);
        Assert.Empty(rig.Emails.Sent);
        rig.Direct.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StartConversation_ACommercialMessageToAnAddressThatOptedOut_IsRefused()
    {
        await Suppression().AddToSuppressionListAsync(_world.Scope.OrgId, GuestAddress, "unsubscribe");
        var rig = Rig();

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => SendAsync(rig));

        Assert.Equal(MessagePurposeRules.CampaignNeedsConsentCode, refused.Code);
        Assert.Empty(rig.Emails.Sent);
    }

    [Fact]
    public async Task StartConversation_ACommercialMessageWithoutTheOptOutLink_IsRefusedBeforeAnyRead()
    {
        var rig = Rig(optOutConfigured: false);

        var refused = await Assert.ThrowsAsync<DomainConflictException>(() => SendAsync(rig));

        Assert.Equal(MessagePurposeRules.CampaignOptOutUnavailableCode, refused.Code);
        Assert.Empty(rig.Emails.Sent);
        rig.Client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StartConversation_ACommercialMessageOnAnOtaConversation_IsRefused()
    {
        var rig = Rig();

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            rig.Service.StartConversationAsync(_world.Scope.OrgWide, _world.GrantedChannelBooking.Id, "Offerta", Key, null,
                MessageOrigin.Automation, MessagePurpose.Commercial));

        Assert.Equal(MessagePurposeRules.CampaignNeedsEmailCode, refused.Code);
        rig.NothingWasSent();
        Assert.Empty(rig.Emails.Sent);
    }
}
