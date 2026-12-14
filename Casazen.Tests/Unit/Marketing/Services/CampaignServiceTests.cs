using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Logging;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using System.Text.Json;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CampaignServiceTests
{
    // Not a reserved name: the campaigns leave the reserved domains out of every audience. The e-mail sender is a mock, nothing is sent.
    internal const string GuestDomain = "casazen-ospiti.it";

    private const string LinkSecret = "test-signed-link-secret-0123456789abcdef";
    private const string WebApp = "https://app.casazen.test";
    private const string Api = "https://api.casazen.test";

    internal static MarketingUnsubscribeLinks Links(string? secret = LinkSecret) =>
        new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [MarketingUnsubscribeLinks.SecretVariable] = secret,
                ["App:ApiBaseUrl"] = Api,
            }).Build(),
            new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = WebApp })),
            TimeProvider.System,
            CrmTestIndex.Create());

    internal sealed record SentCampaignEmail(string To, string Html, IReadOnlyDictionary<string, string> Headers, string? FromName, string? ReplyTo);

    internal static Mock<IEmailService> RecordingSender(List<SentCampaignEmail> sent)
    {
        var email = new Mock<IEmailService>();
        email.Setup(e => e.SendCampaignEmailAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string?>(),
                It.IsAny<Guid>(), It.IsAny<string?>()))
            .Callback<string, string, string, IReadOnlyDictionary<string, string>, string?, Guid, string?>(
                (to, _, html, headers, fromName, _, replyTo) => sent.Add(new SentCampaignEmail(to, html, headers, fromName, replyTo)))
            .ReturnsAsync(EmailSendResult.Sent());
        return email;
    }

    [Fact]
    public async Task Campaign_UnsubscribeLink_IsSignedWithoutTheAddress_AndTheHeadersOfferTheOneClick()
    {
        var (options, orgId, campaignId) = await SeedApprovedCampaignAsync("Guest.Person+promo@Casazen-Ospiti.IT", org =>
        {
            org.LegalName = "Rossi Ospitalità S.r.l.";
            org.RegisteredOffice = "Via Roma 1, 00100 Roma";
            org.ContactEmail = "titolare@rossi-host.it";
            org.ContactEmailPublic = false;
        });
        var sent = new List<SentCampaignEmail>();
        var email = RecordingSender(sent);
        var links = Links();

        await using (var context = new AppDbContext(options))
            await NewService(context, email.Object, links).SendCampaignAsync(campaignId);

        var (to, html, headers, _, replyTo) = Assert.Single(sent);
        Assert.Equal("Guest.Person+promo@Casazen-Ospiti.IT", to);
        Assert.Contains("Comunicazione commerciale di Rossi Ospitalità S.r.l.", html);
        Assert.Contains("Via Roma 1, 00100 Roma", html);
        Assert.Contains("Per scriverci rispondi a questa e-mail.", html);
        Assert.DoesNotContain("titolare@rossi-host.it", html);
        Assert.Equal("titolare@rossi-host.it", replyTo);
        Assert.DoesNotContain(GuestDomain, html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%40", html);

        // E07/F06/US01/T02: the hash in the link is the keyed one (HMAC of the normalized address), never the plain SHA-256.
        var emailHash = CrmTestIndex.Create().Hash(ShowcaseBookingRules.NormalizeEmail(to));
        Assert.NotEqual(SuppressionService.LegacyEmailHash(to), emailHash);
        var page = $"{WebApp}/unsubscribe#orgId={orgId:D}&amp;emailHash={emailHash}&amp;expiresAt=";
        Assert.Contains($"href=\"{page}", html);

        var oneClick = headers["List-Unsubscribe"];
        Assert.StartsWith($"<{Api}/api/public/marketing/unsubscribe?orgId={orgId:D}&emailHash={emailHash}&expiresAt=", oneClick);
        Assert.DoesNotContain(GuestDomain, oneClick, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("List-Unsubscribe=One-Click", headers["List-Unsubscribe-Post"]);

        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(oneClick.Trim('<', '>')).Query);
        var (expiresAt, signature) = (query["expiresAt"].ToString(), query["signature"].ToString());
        Assert.Equal(emailHash, query["emailHash"].ToString());
        Assert.Equal(MarketingUnsubscribeCheck.Valid, links.Verify(orgId, emailHash, expiresAt, signature));
        Assert.Equal(
            MarketingUnsubscribeCheck.InvalidSignature,
            links.Verify(orgId, CrmTestIndex.Create().Hash($"someone.else@{GuestDomain}"), expiresAt, signature));

        await using var verify = new AppDbContext(options);
        var campaign = await verify.Campaigns.SingleAsync(c => c.Id == campaignId);
        Assert.Equal((CampaignStatus.Sent, 1, 0), (campaign.Status, campaign.SentCount, campaign.ErrorCount));
    }

    [Fact]
    public async Task SendCampaign_SkipsAddressesOnReservedDomains_WithoutCountingThemAsErrors()
    {
        var (options, orgId, campaignId) = await SeedApprovedCampaignAsync($"real@{GuestDomain}");
        await using (var seed = new AppDbContext(options))
        {
            AddContact(seed, orgId, "demo.guest@example.com");
            AddContact(seed, orgId, "qa@stay.test");
            await seed.SaveChangesAsync();
        }
        var sent = new List<SentCampaignEmail>();

        await using (var context = new AppDbContext(options))
        {
            var segmentId = await context.Campaigns.Where(c => c.Id == campaignId).Select(c => c.SegmentId).SingleAsync();
            var service = NewService(context, RecordingSender(sent).Object, Links());
            Assert.Equal(1, (await service.PreviewReachAsync(segmentId, new HostScope(orgId), null)).Reachable);
            await service.SendCampaignAsync(campaignId);
        }

        Assert.Equal($"real@{GuestDomain}", Assert.Single(sent).To);
        await using var verify = new AppDbContext(options);
        var campaign = await verify.Campaigns.SingleAsync(c => c.Id == campaignId);
        Assert.Equal((1, 0), (campaign.SentCount, campaign.ErrorCount));
        Assert.Single(await verify.CampaignDeliveries.ToListAsync());
    }

    [Fact]
    public async Task SendCampaign_WithoutLegalDataOrAValidContactEmail_SignsWithTheAccountName_AndOffersNoReply()
    {
        var (options, _, campaignId) = await SeedApprovedCampaignAsync($"guest@{GuestDomain}", org =>
        {
            org.Name = "host-42";
            org.DisplayName = " ";
            org.ContactEmail = "not an address";
        });
        var sent = new List<SentCampaignEmail>();

        await using (var context = new AppDbContext(options))
            await NewService(context, RecordingSender(sent).Object, Links()).SendCampaignAsync(campaignId);

        var email = Assert.Single(sent);
        Assert.Equal("host-42", email.FromName);
        Assert.Null(email.ReplyTo);
        Assert.Contains("Comunicazione commerciale di host-42", email.Html);
        Assert.DoesNotContain("Per scriverci", email.Html);
    }

    [Fact]
    public void ComposeEmailBody_TracksTheLinksOfTheBodyOnly()
    {
        var campaignId = Guid.NewGuid();
        var sender = new MarketingSender("Rossi S.r.l.", null, null, null, "info@rossi.example.it", null, true, true);

        var html = CampaignService.ComposeEmailBody("<p><a href=\"https://villa.example.it/offerta\">Prenota</a></p>", campaignId,
            "https://app.casazen.test/unsubscribe#x=1", sender, System.Globalization.CultureInfo.GetCultureInfo("it-IT"));

        Assert.Contains($"https://villa.example.it/offerta?utm_source=campaign&amp;utm_medium=email&amp;utm_campaign={campaignId}", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "utm_source"));
        Assert.Contains("href=\"mailto:info@rossi.example.it\"", html);
        Assert.Contains("href=\"https://app.casazen.test/unsubscribe#x=1\"", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoftOptInRequiresAConfirmedAddressForCampaigns(bool confirmed)
    {
        var (options, orgId, campaignId) = await SeedApprovedCampaignAsync($"existing@{GuestDomain}");
        await using var db = new AppDbContext(options);
        var contact = await db.GuestContacts.SingleAsync();
        contact.LegalBasis = GuestContactLegalBasis.SoftOptIn;
        contact.Confirmation = confirmed ? GuestContactConfirmation.Confirmed : GuestContactConfirmation.Unconfirmed;
        await db.SaveChangesAsync();
        var segmentId = await db.Campaigns.Where(c => c.Id == campaignId).Select(c => c.SegmentId).SingleAsync();
        var service = NewService(db, Mock.Of<IEmailService>(), Links());
        Assert.Equal(confirmed ? 1 : 0, (await service.PreviewReachAsync(segmentId, new HostScope(orgId), null)).Reachable);
    }

    [Fact]
    public async Task WithdrawalAfterApprovalSkipsTheRecipient()
    {
        var (options, _, id) = await SeedApprovedCampaignAsync($"withdrawn@{GuestDomain}");
        var email = new Mock<IEmailService>(MockBehavior.Strict);
        await using var db = new AppDbContext(options);
        var contact = await db.GuestContacts.SingleAsync();
        contact.IsSuppressed = true;
        await db.SaveChangesAsync();
        await NewService(db, email.Object, Links()).SendCampaignAsync(id);
        Assert.Empty(await db.CampaignDeliveries.ToListAsync());
        email.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The monthly limit and «already received this campaign» count the person, not the profile: what was sent to a profile since merged into the
    /// one of the address counts for it.
    /// </summary>
    [Theory]
    [InlineData(2, false, false)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    public async Task SendCampaign_DeliveriesOfAMergedProfile_CountForThePerson_Test(int sentToMerged, bool includesThisCampaign, bool expectSent)
    {
        var (options, orgId, campaignId) = await SeedApprovedCampaignAsync($"anna.rossi@{GuestDomain}");
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        await using (var seed = new AppDbContext(options))
        {
            var survivor = await seed.GuestCrmProfiles.SingleAsync();
            var merged = new GuestCrmProfile { OrgId = orgId, CompositeKeyHash = Guid.NewGuid().ToString("N"), MergedIntoProfileId = survivor.Id };
            seed.GuestCrmProfiles.Add(merged);
            for (var slot = 1; slot <= sentToMerged; slot++)
            {
                seed.CampaignDeliveries.Add(new CampaignDelivery
                {
                    OrgId = orgId,
                    CampaignId = includesThisCampaign && slot == 1 ? campaignId : Guid.NewGuid(),
                    ProfileId = merged.Id,
                    ContactId = Guid.NewGuid(),
                    Month = now.Year * 100 + now.Month,
                    Slot = slot,
                    Status = "Sent",
                    CreatedAt = now.AddDays(-1),
                });
            }

            await seed.SaveChangesAsync();
        }

        var email = new Mock<IEmailService>();
        email.Setup(e => e.SendCampaignEmailAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<Guid>(),
                It.IsAny<string?>()))
            .ReturnsAsync(EmailSendResult.Sent());
        await using (var db = new AppDbContext(options))
            await NewService(db, email.Object, Links()).SendCampaignAsync(campaignId);

        email.Verify(e => e.SendCampaignEmailAsync(
                $"anna.rossi@{GuestDomain}", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string?>(),
                It.IsAny<Guid>(), It.IsAny<string?>()),
            expectSent ? Times.Once() : Times.Never());
        await using var verify = new AppDbContext(options);
        Assert.Equal(sentToMerged + (expectSent ? 1 : 0), await verify.CampaignDeliveries.CountAsync());
    }

    [Fact]
    public void PermanentUnsubscribeIsBoundToTheOrganizationAndDelivery()
    {
        var org = Guid.NewGuid();
        var delivery = Guid.NewGuid();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [MarketingUnsubscribeLinks.SecretVariable] = LinkSecret,
            ["App:ApiBaseUrl"] = Api,
        }).Build();
        var links = new MarketingUnsubscribeLinks(config, new PublicSiteLinks(Options.Create(
            new PublicSiteOptions { PublicSiteBaseUrl = WebApp })), clock, CrmTestIndex.Create());
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(links.Create(org, $"guest@{GuestDomain}", delivery).OneClickUrl!).Query);
        var hash = query["emailHash"].ToString();
        var token = query["expiresAt"].ToString();
        var signature = query["signature"].ToString();
        clock.Advance(TimeSpan.FromDays(3650));
        Assert.Equal(MarketingUnsubscribeCheck.Valid, links.Verify(org, hash, token, signature));
        Assert.Equal(MarketingUnsubscribeCheck.InvalidSignature, links.Verify(Guid.NewGuid(), hash, token, signature));
        Assert.Equal(MarketingUnsubscribeCheck.InvalidSignature, links.Verify(org, hash, $"v2-{Guid.NewGuid():N}", signature));
    }

    [Fact]
    public async Task Campaign_WithoutTheLinkSecret_SendsNothing()
    {
        var (options, _, campaignId) = await SeedApprovedCampaignAsync($"guest@{GuestDomain}");
        var email = new Mock<IEmailService>(MockBehavior.Strict);

        await using (var context = new AppDbContext(options))
        {
            await Assert.ThrowsAsync<EmailConfigurationException>(
                () => NewService(context, email.Object, Links(secret: null)).SendCampaignAsync(campaignId));
        }

        await using var verify = new AppDbContext(options);
        Assert.Equal(CampaignStatus.Scheduled, (await verify.Campaigns.SingleAsync(c => c.Id == campaignId)).Status);
    }

    /// <summary>
    /// Proof test (permission rule, E07/F06/US01/T01): the module is closed behind <c>Features:CrmMarketing</c> and the Hangfire job is the way a
    /// campaign leaves, so a campaign scheduled before the module was closed must not send a real e-mail while the flag is off. Whatever the state
    /// of the key and of the link secret (here both missing, so that the old code failed and the job was retried), no e-mail is attempted, the job
    /// does not fail, one warning in the log names the campaign and the flag, and the campaign goes back to Approved with no schedule: an explicit
    /// state the host can schedule again once the module is on, not a campaign left Scheduled for a send that will not happen.
    /// </summary>
    [Fact]
    public async Task SendCampaign_WithTheModuleOff_SendsNothingAndPutsTheCampaignBackToApproved_Test()
    {
        var (options, orgId, campaignId) = await SeedApprovedCampaignAsync($"guest.person@{GuestDomain}");
        await using (var seed = new AppDbContext(options))
        {
            var scheduled = await seed.Campaigns.SingleAsync(c => c.Id == campaignId);
            scheduled.Status = CampaignStatus.Scheduled;
            scheduled.ScheduledAt = DateTime.UtcNow.AddMinutes(-1);
            await seed.SaveChangesAsync();
        }

        var email = new Mock<IEmailService>();
        var log = new CapturingLogger<CampaignService>();
        await using (var context = new AppDbContext(options))
        {
            var withoutTheKey = CrmTestIndex.Create(key: null);
            var service = new CampaignService(
                context,
                new ConditionEvaluator(Mock.Of<ILogger<ConditionEvaluator>>()),
                new SuppressionService(context, withoutTheKey, Mock.Of<ILogger<SuppressionService>>()),
                email.Object,
                Links(secret: null),
                Mock.Of<IBackgroundJobClient>(),
                new TestFeatureFlags(),
                TimeProvider.System,
                log);

            await service.SendCampaignAsync(campaignId);
        }

        email.VerifyNoOtherCalls();
        await using var verify = new AppDbContext(options);
        var campaign = await verify.Campaigns.SingleAsync(c => c.Id == campaignId);
        Assert.Equal(CampaignStatus.Approved, campaign.Status);
        Assert.Null(campaign.ScheduledAt);
        Assert.Null(campaign.SentAt);
        Assert.Equal((0, 0), (campaign.SentCount, campaign.ErrorCount));

        var warning = Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("CRM is unavailable", warning.Message);
        Assert.Equal(campaignId, Assert.IsType<Guid>(warning.Values["CampaignId"]));
        Assert.Equal(orgId, Assert.IsType<Guid>(warning.Values["OrgId"]));
        Assert.DoesNotContain(GuestDomain, log.AllOutput, StringComparison.OrdinalIgnoreCase);
    }

    internal static CampaignService NewService(AppDbContext context, IEmailService email, MarketingUnsubscribeLinks links) =>
        new(
            context,
            new ConditionEvaluator(Mock.Of<ILogger<ConditionEvaluator>>()),
            new SuppressionService(context, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>()),
            email,
            links,
            Mock.Of<IBackgroundJobClient>(),
            ModuleOn(),
            TimeProvider.System,
            Mock.Of<ILogger<CampaignService>>(), configuration: CommercialTestWorkspace.Configuration);

    [Fact]
    public async Task ScheduledCampaignAfterCrmRemovalFailsWithoutSendingEmail()
    {
        var (options, orgId, campaignId) = await SeedApprovedCampaignAsync("guest@example.com");
        await using var db = new AppDbContext(options);
        var campaign = await db.Campaigns.SingleAsync(c => c.Id == campaignId);
        campaign.Status = CampaignStatus.Scheduled;
        var org = await db.Orgs.SingleAsync(o => o.Id == orgId);
        org.CommercialPaidAddonsJson = "[]";
        await db.SaveChangesAsync();

        var email = new Mock<IEmailService>(MockBehavior.Strict);
        await NewService(db, email.Object, Links()).SendCampaignAsync(campaignId);
        Assert.Equal((CampaignStatus.Failed, CampaignSendErrors.CrmUnavailable), (campaign.Status, campaign.LastError));
        email.VerifyNoOtherCalls();
    }

    private static IFeatureFlags ModuleOn() => new TestFeatureFlags(FeatureFlags.CrmMarketing);

    internal static GuestCrmProfile AddContact(AppDbContext db, Guid orgId, string email, bool confirmed = true)
    {
        var profile = new GuestCrmProfile { OrgId = orgId, CompositeKeyHash = Guid.NewGuid().ToString("N") };
        db.GuestCrmProfiles.Add(profile);
        db.GuestContacts.Add(new GuestContact
        {
            OrgId = orgId,
            GuestCrmProfileId = profile.Id,
            Channel = GuestContactChannel.Email,
            Value = email,
            ValueHash = CrmTestIndex.Create().Hash(ShowcaseBookingRules.NormalizeEmail(email)),
            LegalBasis = GuestContactLegalBasis.Consent,
            Confirmation = confirmed ? GuestContactConfirmation.Confirmed : GuestContactConfirmation.Unconfirmed,
        });
        return profile;
    }

    private static async Task<(DbContextOptions<AppDbContext> Options, Guid OrgId, Guid CampaignId)> SeedApprovedCampaignAsync(string guestEmail,
        Action<OrgEntity>? configureOrg = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        var orgId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        await using var context = new AppDbContext(options);
        var org = CommercialTestWorkspace.Create(orgId, "crm");
        configureOrg?.Invoke(org);
        context.Orgs.Add(org);
        AddContact(context, orgId, guestEmail);
        context.Guests.Add(new Guest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Email = guestEmail,
            FirstName = "Ospite",
            LastName = "Promo",
            MarketingConsent = true,
            MarketingConsentDate = DateTime.UtcNow.AddDays(-30),
            IsDeleted = false,
        });
        context.GuestSegments.Add(new GuestSegment
        {
            Id = segmentId,
            OrgId = orgId,
            Name = "All guests",
            ConditionJson = JsonSerializer.Serialize(new Condition { Version = "1.0", Groups = new List<ConditionGroup>() }),
        });
        context.Campaigns.Add(new Campaign
        {
            Id = campaignId,
            OrgId = orgId,
            SegmentId = segmentId,
            Subject = "Offerta",
            Body = "<p>Torna a trovarci</p>",
            Status = CampaignStatus.Scheduled,
            ScheduledAt = DateTime.UtcNow.AddMinutes(-1),
            CreatedAt = DateTime.UtcNow,
        });
        await context.SaveChangesAsync();

        return (options, orgId, campaignId);
    }

    /// <summary>
    /// Proof test for AC-NF24-2: proves that guests without marketing consent are excluded from campaign sends.
    /// Without this check, the org would send unwanted marketing emails to guests who never opted in (GDPR Article 6).
    /// </summary>
    [Fact]
    public async Task Campaign_ConsentRequired()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        var orgId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();

        var guestWithConsent = new Guest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Email = $"consented@{GuestDomain}",
            FirstName = "Alice",
            LastName = "Consented",
            MarketingConsent = true,
            MarketingConsentDate = DateTime.UtcNow.AddDays(-30),
            IsDeleted = false
        };

        var guestWithoutConsent = new Guest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Email = $"no-consent@{GuestDomain}",
            FirstName = "Bob",
            LastName = "NoConsent",
            MarketingConsent = false,
            IsDeleted = false
        };

        var segment = new GuestSegment
        {
            Id = segmentId,
            OrgId = orgId,
            Name = "All guests",
            ConditionJson = JsonSerializer.Serialize(new Condition
            {
                Version = "1.0",
                Groups = new List<ConditionGroup>()
            })
        };

        await using (var context = new AppDbContext(options))
        {
            AddContact(context, orgId, guestWithConsent.Email);
            AddContact(context, orgId, guestWithoutConsent.Email, false);
            context.Guests.AddRange(guestWithConsent, guestWithoutConsent);
            context.GuestSegments.Add(segment);
            await context.SaveChangesAsync();
        }

        await using (var context = new AppDbContext(options))
        {
            var logger = Mock.Of<ILogger<CampaignService>>();
            var conditionEvaluator = new ConditionEvaluator(Mock.Of<ILogger<ConditionEvaluator>>());
            var suppressionService = new SuppressionService(context, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>());
            var backgroundJobClient = Mock.Of<IBackgroundJobClient>();
            var timeProvider = TimeProvider.System;

            var service = new CampaignService(
                context,
                conditionEvaluator,
                suppressionService,
                Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
                Links(),
                backgroundJobClient,
                ModuleOn(),
                timeProvider,
                logger);

            var scope = new HostScope(orgId);
            var recipients = await service.GetRecipientsAsync(segmentId, orgId, scope);

            Assert.Single(recipients);
            Assert.Contains($"consented@{GuestDomain}", recipients);
            Assert.DoesNotContain($"no-consent@{GuestDomain}", recipients);
        }
    }

    /// <summary>
    /// Proof test for AC-NF24-11: proves that suppressed emails (one-click unsubscribe) are excluded from campaign sends.
    /// Without this check, unsubscribed users would receive unwanted emails after explicitly opting out (CAN-SPAM, GDPR).
    /// </summary>
    [Fact]
    public async Task Campaign_SuppressionListChecked()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        var orgId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();

        var suppressedEmail = $"unsubscribed@{GuestDomain}";

        var guestSuppressed = new Guest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Email = suppressedEmail,
            FirstName = "Charlie",
            LastName = "Unsubscribed",
            MarketingConsent = true,
            MarketingConsentDate = DateTime.UtcNow.AddDays(-30),
            IsDeleted = false
        };

        var guestNotSuppressed = new Guest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Email = $"active@{GuestDomain}",
            FirstName = "Diana",
            LastName = "Active",
            MarketingConsent = true,
            MarketingConsentDate = DateTime.UtcNow.AddDays(-30),
            IsDeleted = false
        };

        var segment = new GuestSegment
        {
            Id = segmentId,
            OrgId = orgId,
            Name = "All consented",
            ConditionJson = JsonSerializer.Serialize(new Condition
            {
                Version = "1.0",
                Groups = new List<ConditionGroup>()
            })
        };

        await using (var context = new AppDbContext(options))
        {
            AddContact(context, orgId, guestSuppressed.Email);
            AddContact(context, orgId, guestNotSuppressed.Email);
            context.Guests.AddRange(guestSuppressed, guestNotSuppressed);
            context.GuestSegments.Add(segment);
            await context.SaveChangesAsync();

            var suppressionService = new SuppressionService(context, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>());
            await suppressionService.AddToSuppressionListAsync(orgId, suppressedEmail, "unsubscribe");
        }

        await using (var context = new AppDbContext(options))
        {
            var logger = Mock.Of<ILogger<CampaignService>>();
            var conditionEvaluator = new ConditionEvaluator(Mock.Of<ILogger<ConditionEvaluator>>());
            var suppressionService = new SuppressionService(context, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>());
            var backgroundJobClient = Mock.Of<IBackgroundJobClient>();
            var timeProvider = TimeProvider.System;

            var service = new CampaignService(
                context,
                conditionEvaluator,
                suppressionService,
                Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
                Links(),
                backgroundJobClient,
                ModuleOn(),
                timeProvider,
                logger);

            var scope = new HostScope(orgId);
            var recipients = await service.GetRecipientsAsync(segmentId, orgId, scope);

            Assert.Single(recipients);
            Assert.Contains($"active@{GuestDomain}", recipients);
            Assert.DoesNotContain(suppressedEmail, recipients);
        }
    }

    [Fact]
    public async Task Campaign_StatusWorkflow()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        var orgId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();

        var segment = new GuestSegment
        {
            Id = segmentId,
            OrgId = orgId,
            Name = "Test segment",
            ConditionJson = JsonSerializer.Serialize(new Condition { Version = "1.0", Groups = new List<ConditionGroup>() })
        };

        await using (var context = new AppDbContext(options))
        {
            context.GuestSegments.Add(segment);
            await context.SaveChangesAsync();
        }

        await using (var context = new AppDbContext(options))
        {
            var logger = Mock.Of<ILogger<CampaignService>>();
            var conditionEvaluator = new ConditionEvaluator(Mock.Of<ILogger<ConditionEvaluator>>());
            var suppressionService = new SuppressionService(context, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>());
            var backgroundJobClient = Mock.Of<IBackgroundJobClient>();
            var timeProvider = TimeProvider.System;

            var queue = new Mock<IApprovalQueueService>();
            queue
                .Setup(q => q.SubmitForApprovalAsync(
                    orgId,
                    ApprovalItemTypes.Campaign,
                    It.IsAny<Guid>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<string?>(),
                    It.IsAny<Guid?>(),
                    ApprovalOriginActions.ApproveCampaign,
                    It.IsAny<decimal?>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApprovalQueueItem { OrgId = orgId, ItemType = ApprovalItemTypes.Campaign });

            var service = new CampaignService(
                context,
                conditionEvaluator,
                suppressionService,
                Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
                Links(),
                backgroundJobClient,
                ModuleOn(),
                timeProvider,
                logger,
                queue.Object);

            var campaign = await service.CreateDraftAsync(
                orgId,
                segmentId,
                "Test subject",
                "<p>Test body</p>",
                false);

            Assert.Equal(CampaignStatus.Draft, campaign.Status);

            await service.SubmitForApprovalAsync(campaign.Id, orgId);

            var campaignAfterSubmit = await context.Campaigns.FindAsync(campaign.Id);
            Assert.NotNull(campaignAfterSubmit);
            Assert.Equal(CampaignStatus.PendingApproval, campaignAfterSubmit.Status);
            queue.Verify(
                q => q.SubmitForApprovalAsync(
                    orgId,
                    ApprovalItemTypes.Campaign,
                    campaign.Id,
                    "Test subject\n\n<p>Test body</p>",
                    false,
                    It.IsAny<string?>(),
                    It.IsAny<Guid?>(),
                    ApprovalOriginActions.ApproveCampaign,
                    It.IsAny<decimal?>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);

            await service.MarkApprovedAsync(campaign.Id, orgId, null, null);

            var scheduledTime = DateTime.UtcNow.AddDays(1);
            await service.ScheduleAsync(campaign.Id, scheduledTime, orgId);

            var campaignAfterSchedule = await context.Campaigns.FindAsync(campaign.Id);
            Assert.NotNull(campaignAfterSchedule);
            Assert.Equal(CampaignStatus.Scheduled, campaignAfterSchedule.Status);
            Assert.Equal(scheduledTime, campaignAfterSchedule.ScheduledAt);
        }
    }
}
