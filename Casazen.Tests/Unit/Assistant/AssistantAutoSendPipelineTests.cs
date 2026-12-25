using Casazen.Core.Assistant;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Messages.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Assistant;

public sealed class AssistantAutoSendPipelineTests : IDisposable
{
    private readonly AssistantDraftRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task ProcessInbound_AutoSendOnAndConfidenceOverTheThreshold_SendsWithoutAnyone()
    {
        await SeedAsync(autoSend: true);
        var message = await _rig.GuestWritesAsync("Dove posso parcheggiare?");
        var outbound = AnswerSends();

        var outcome = await _rig.Service(Gate()).ProcessInboundAsync(_rig.OrgId, _rig.Key, message.Id, AssistantProcessOptions.Automatic);

        Assert.Equal(AssistantDecision.AutoSent, outcome.Decision);
        Assert.False(await _rig.Db.ApprovalQueueItems.AnyAsync());
        Assert.Equal(outbound, (await _rig.Db.AssistantDecisionLogs.SingleAsync()).OutboundMessageId);
    }

    [Fact]
    public async Task ProcessInbound_AutoSendOffForTheOrganization_QueuesTheDraft()
    {
        await SeedAsync(autoSend: false);
        var message = await _rig.GuestWritesAsync("Dove posso parcheggiare?");

        var outcome = await _rig.Service(Gate()).ProcessInboundAsync(_rig.OrgId, _rig.Key, message.Id, AssistantProcessOptions.Automatic);

        Assert.Equal(AssistantDecision.Drafted, outcome.Decision);
        Assert.Equal([AutoSendRules.SwitchOffCode], (await _rig.Db.AssistantDecisionLogs.SingleAsync()).GateFailures);
        NothingSent();
    }

    [Fact]
    public async Task ProcessInbound_APropertyTurnsAutoSendOn_WhileTheOrganizationKeepsItOff()
    {
        await SeedAsync(autoSend: false);
        await AssistantTestKit.Rules(_rig.Db, _rig.Clock).SavePropertySettingsAsync(
            _rig.OrgId, _rig.World.Granted.Id, new PropertyAssistantSettingsInput(null, null, null, null, null, null, null, AutoSend: true), _rig.World.OwnerUserId);
        var message = await _rig.GuestWritesAsync("Dove posso parcheggiare?");
        AnswerSends();

        var outcome = await _rig.Service(Gate()).ProcessInboundAsync(_rig.OrgId, _rig.Key, message.Id, AssistantProcessOptions.Automatic);

        Assert.Equal(AssistantDecision.AutoSent, outcome.Decision);
    }

    [Fact]
    public async Task ProcessInbound_APropertyThresholdAboveTheConfidence_QueuesTheDraft()
    {
        await SeedAsync(autoSend: true);
        await AssistantTestKit.Rules(_rig.Db, _rig.Clock).SavePropertySettingsAsync(
            _rig.OrgId, _rig.World.Granted.Id, new PropertyAssistantSettingsInput(null, null, null, null, null, 0.95m, null), _rig.World.OwnerUserId);
        var message = await _rig.GuestWritesAsync("Dove posso parcheggiare?");

        var outcome = await _rig.Service(Gate()).ProcessInboundAsync(_rig.OrgId, _rig.Key, message.Id, AssistantProcessOptions.Automatic);

        Assert.Equal(AssistantDecision.Drafted, outcome.Decision);
        Assert.Equal([AutoSendRules.BelowThresholdCode], (await _rig.Db.AssistantDecisionLogs.SingleAsync()).GateFailures);
        NothingSent();
    }

    [Fact]
    public async Task ProcessInbound_AnAgentAnswersThisHouse_LeavesTheDraftToAPerson()
    {
        await SeedAsync(autoSend: true);
        var message = await _rig.GuestWritesAsync("Dove posso parcheggiare?");
        var desk = new Mock<IGuestConversationDesk>();
        desk.Setup(d => d.IsFollowedByAgentAsync(_rig.OrgId, _rig.World.Granted.Id, It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var outcome = await _rig.Service(new ThresholdAutoSendGate(_rig.Db, _rig.Flags, desk.Object)).ProcessInboundAsync(_rig.OrgId, _rig.Key, message.Id, AssistantProcessOptions.Automatic);

        Assert.Equal(AssistantDecision.Drafted, outcome.Decision);
        Assert.Equal([AutoSendVerdict.AgentAnswersCode], (await _rig.Db.AssistantDecisionLogs.SingleAsync()).GateFailures);
        NothingSent();
    }

    [Fact]
    public async Task ProcessInbound_FeatureOff_NeverSends()
    {
        await SeedAsync(autoSend: true);
        _rig.Flags.Set(FeatureFlags.AssistantAutoSend, false);
        var message = await _rig.GuestWritesAsync("Dove posso parcheggiare?");

        var outcome = await _rig.Service(Gate()).ProcessInboundAsync(_rig.OrgId, _rig.Key, message.Id, AssistantProcessOptions.Automatic);

        Assert.Equal(AssistantDecision.Drafted, outcome.Decision);
        Assert.Equal([AutoSendVerdict.NotEnabledCode], (await _rig.Db.AssistantDecisionLogs.SingleAsync()).GateFailures);
        NothingSent();
    }

    [Fact]
    public async Task ProcessInbound_TheGuideDisagreesWithTheListing_QueuesTheDraftAndSaysSo()
    {
        await SeedAsync(autoSend: true);
        _rig.Flags.Set(FeatureFlags.AssistantHouseGuideKnowledge, true);
        var property = await _rig.Db.Properties.SingleAsync(p => p.Id == _rig.World.Granted.Id);
        property.Amenities = [PropertyAmenity.FreeParking];
        property.GuestHouseGuideJson = AssistantTestKit.Guides.Protect(property.Id, new GuestHouseGuide { Parking = "Parcheggio a pagamento, 15 euro al giorno" });
        await _rig.Db.SaveChangesAsync();
        _rig.Db.ChangeTracker.Clear();
        var message = await _rig.GuestWritesAsync("Dove posso parcheggiare?");

        var outcome = await _rig.Service(Gate()).ProcessInboundAsync(_rig.OrgId, _rig.Key, message.Id, AssistantProcessOptions.Automatic);

        Assert.Equal(AssistantDecision.Drafted, outcome.Decision);
        Assert.Contains(AutoSendRules.SourcesConflictCode, (await _rig.Db.AssistantDecisionLogs.SingleAsync()).GateFailures);
        Assert.Contains("· house guide] Parcheggio: Parcheggio a pagamento", _rig.EverythingSentToTheProvider(), StringComparison.Ordinal);
        NothingSent();
    }

    private async Task SeedAsync(bool autoSend)
    {
        await _rig.SeedAsync();
        _rig.Flags.Set(FeatureFlags.AssistantAutoSend, true);
        await AssistantTestKit.Rules(_rig.Db, _rig.Clock).SaveAsync(
            _rig.OrgId,
            AssistantTestKit.RulesInput(languages: ["it", "en"], signature: AssistantDraftRig.Signature, threshold: 0.9m, autoSend: autoSend),
            _rig.World.OwnerUserId);
        _rig.Db.ChangeTracker.Clear();
    }

    private ThresholdAutoSendGate Gate() => new(_rig.Db, _rig.Flags);

    private Guid AnswerSends()
    {
        var outbound = Guid.NewGuid();
        _rig.Replies
            .Setup(r => r.ReplyAsync(
                It.IsAny<HostScope>(), It.IsAny<MessageThreadKey>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<MessageOrigin>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MessageReplyResult(
                MessageContactChannel.Ota,
                _rig.Key,
                new MessageHubMessage(outbound, OtaMessageDirection.Outbound, MessageOrigin.Assistant, "parking", null, "text", AssistantDraftRig.Now.UtcDateTime, null, OtaMessageDeliveryState.Sent, null),
                OtaMessageDeliveryState.Sent,
                false,
                null));
        return outbound;
    }

    private void NothingSent() =>
        _rig.Replies.Verify(
            r => r.ReplyAsync(
                It.IsAny<HostScope>(), It.IsAny<MessageThreadKey>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<MessageOrigin>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
}
