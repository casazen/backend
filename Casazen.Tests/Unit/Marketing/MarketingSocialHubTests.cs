using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Marketing;
using Casazen.Infrastructure.Services;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingSocialHubTests
{
    private static readonly string[] HubFlags =
        [FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingSocialPublishing, FeatureFlags.MarketingSocialHub];

    private sealed class Publisher : ISocialPublisher, IHostedSocialLink
    {
        public Queue<SocialPublishResult> Answers { get; } = new();
        public List<SocialPublishRequest> Sent { get; } = [];
        public string Name => "fake";
        public bool IsConfigured => true;
        public IReadOnlyList<string> Platforms => ["instagram", "facebook", "linkedin"];

        public Task<SocialProfile> CreateProfileAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SocialProfile("profile-" + title, "ref"));

        public Task<Uri> LinkUrlAsync(string profileKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Uri("https://link.example.org/" + profileKey));

        public Task<IReadOnlyList<SocialAccount>> AccountsAsync(SocialCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SocialAccount>>([new("instagram", "Villa Aurora", "villa.aurora", null), new("facebook", "Villa Aurora", null, null)]);

        public Task<SocialPublishResult> PublishAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
            CancellationToken cancellationToken = default)
        {
            Sent.Add(request);
            return Task.FromResult(Answers.Dequeue());
        }
    }

    private sealed record Fixture(AppDbContext Db, MarketingStudio Studio, MarketingSocialService Social, Publisher Publisher,
        Mock<IBackgroundJobClient> Jobs, Mock<IPushNotificationService> Push, HostScope Scope, MarketingAsset Asset);

    private const string Copy = """{"subject":"Autunno","headline":"Ottobre","body":"Vendemmia e camino.","callToAction":"Prenota","hashtags":["Lucca"]}""";

    private static async Task<Fixture> ArrangeAsync(params string[] flags)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var studio = MarketingContentStudioTests.Studio(seed.Db, MarketingContentStudioTests.Ai(Copy, Copy, Copy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "instagram", "Vendemmia"), default);
        var publisher = new Publisher();
        var jobs = new Mock<IBackgroundJobClient>();
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job");
        var push = new Mock<IPushNotificationService>();
        push.Setup(p => p.Enqueue(It.IsAny<string>(), It.IsAny<PushAudience>(), It.IsAny<PushNotificationPayload>())).Returns(true);
        var preferences = new Mock<INotificationPreferenceService>();
        preferences.Setup(p => p.ResolveAsync(It.IsAny<NotificationEventContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NotificationEventContext context, CancellationToken _) =>
                [new NotificationRecipient(context.OnlyUserId!, "host@example.com", NotificationChannels.MobilePush, NotificationChannels.None, null)]);
        var social = new MarketingSocialService(seed.Db,
            new SocialPublishers([publisher], Options.Create(new SocialOptions { Provider = publisher.Name })), jobs.Object,
            new MarketingContentStudioTests.Flags(flags.Length == 0 ? HubFlags : flags), TimeProvider.System, NullLogger<MarketingSocialService>.Instance,
            push: push.Object, notificationPreferences: preferences.Object, configuration: CommercialTestWorkspace.Configuration);
        await social.ConnectAsync(scope, "host", default);
        return new Fixture(seed.Db, studio, social, publisher, jobs, push, scope, asset);
    }

    private static async Task<MarketingSocialPost> PostAsync(Fixture f, SocialPostStatus status, string platforms, DateTime createdAt,
        DateTime? scheduledAt = null, DateTime? publishedAt = null, string results = "[]", Guid? assetId = null)
    {
        var post = new MarketingSocialPost
        {
            OrgId = f.Scope.OrgId,
            AssetId = assetId ?? f.Asset.Id,
            PropertyId = f.Asset.PropertyId,
            Platforms = platforms,
            Status = status,
            Caption = new string('a', 250),
            MediaUrlsJson = """["https://cdn.example.org/1.jpg","https://cdn.example.org/2.jpg"]""",
            ScheduledAt = scheduledAt,
            PublishedAt = publishedAt,
            ResultsJson = results,
            CreatedBy = "host",
            CreatedAt = createdAt,
            Provider = "fake",
        };
        f.Db.MarketingSocialPosts.Add(post);
        await f.Db.SaveChangesAsync();
        return post;
    }

    [Fact]
    public async Task ListPostsAsync_FiltersByStatusPlatformAndPeriod_PagesByCursor_AndDescribesEachPost()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var day = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var published = await PostAsync(f, SocialPostStatus.Published, "instagram,facebook", day, publishedAt: day.AddDays(1));
        var scheduled = await PostAsync(f, SocialPostStatus.Scheduled, "facebook", day.AddDays(2), scheduledAt: DateTime.UtcNow.AddDays(5));
        var failed = await PostAsync(f, SocialPostStatus.Failed, "instagram", day.AddDays(3));

        var all = await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(), default);
        Assert.Equal([scheduled.Id, failed.Id, published.Id], all.Items.Select(i => i.Id));
        Assert.Null(all.Next);
        var item = all.Items.Single(i => i.Id == published.Id);
        Assert.Equal(day.AddDays(1), item.When);
        Assert.Equal("Autunno", item.Subject);
        Assert.Equal("instagram", item.Channel);
        Assert.Equal(f.Asset.PropertyId, item.PropertyId);
        Assert.Equal("https://cdn.example.org/1.jpg", item.MediaUrl);
        Assert.Equal(201, item.CaptionExcerpt.Length);
        Assert.True(all.Items.Single(i => i.Id == scheduled.Id) is { CanCancel: true, CanReschedule: true, CanRetry: false });
        Assert.True(all.Items.Single(i => i.Id == failed.Id) is { CanRetry: true, CanCancel: false });

        var facebook = await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(Platform: "facebook"), default);
        Assert.Equal([scheduled.Id, published.Id], facebook.Items.Select(i => i.Id));
        var notOut = await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(Status: ["failed", "PartiallyPublished"]), default);
        Assert.Equal([failed.Id], notOut.Items.Select(i => i.Id));
        var december = await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(From: day, To: day.AddDays(2)), default);
        Assert.Equal([published.Id], december.Items.Select(i => i.Id));

        var first = await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(Take: 2), default);
        Assert.Equal(2, first.Items.Count);
        var second = await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(Take: 2, Before: first.Next), default);
        Assert.Equal([published.Id], second.Items.Select(i => i.Id));
        Assert.Null(second.Next);
    }

    [Theory]
    [InlineData("Sent", null, null)]
    [InlineData("1", null, null)]
    [InlineData(null, "tiktok", null)]
    [InlineData(null, null, "not-a-cursor")]
    public async Task ListPostsAsync_AnUnknownFilterIsRefused(string? status, string? platform, string? before)
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => f.Social.ListPostsAsync(f.Scope, f.Studio,
            new SocialPostQuery(status is null ? null : [status], platform, null, null, before), default));
        Assert.Equal("marketing_social_filter_invalid", error.Code);
    }

    [Fact]
    public async Task ListPostsAsync_APropertyScopedUserSeesOnlyThePostsOfTheirHomes()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        await PostAsync(f, SocialPostStatus.Published, "facebook", DateTime.UtcNow.AddDays(-1), publishedAt: DateTime.UtcNow);
        var outside = f.Scope with { OwnerId = "someone-else" };

        Assert.Empty((await f.Social.ListPostsAsync(outside, f.Studio, new SocialPostQuery(), default)).Items);
        Assert.Single((await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(), default)).Items);
    }

    [Fact]
    public async Task RetryAsync_PublishesOnlyTheNetworksThatFailed_WithANewPost_AndOnlyFromTheLastPost()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var partly = await PostAsync(f, SocialPostStatus.PartiallyPublished, "instagram,facebook", DateTime.UtcNow.AddHours(-1),
            publishedAt: DateTime.UtcNow.AddHours(-1),
            results: """[{"platform":"instagram","success":true,"postUrl":"https://instagram.com/p/1","error":null},{"platform":"facebook","success":false,"postUrl":null,"error":"meta_permission"}]""");

        var response = await f.Social.RetryAsync(f.Scope, f.Studio, partly.Id, new RetrySocialRequest("/app/short-rent/crm/social"), "host", default);

        Assert.Equal("publishing", response.Outcome);
        Assert.Equal(["facebook"], response.Post!.Platforms);
        Assert.NotEqual(partly.Id, response.Post.Id);
        f.Jobs.Verify(j => j.Create(It.Is<Job>(job => job.Method.Name == "PublishAsync"), It.IsAny<EnqueuedState>()), Times.Once);
        f.Publisher.Answers.Enqueue(new SocialPublishResult("p2", [new("facebook", true, "https://facebook.com/p/2", null)], []));
        await f.Social.RunAsync(response.Post.Id, default);
        Assert.Equal(response.Post.Id.ToString("N"), Assert.Single(f.Publisher.Sent).IdempotencyKey);

        var again = await Assert.ThrowsAsync<DomainConflictException>(() =>
            f.Social.RetryAsync(f.Scope, f.Studio, partly.Id, new RetrySocialRequest(), "host", default));
        Assert.Equal("marketing_social_not_retryable", again.Code);
        var listed = await f.Social.ListPostsAsync(f.Scope, f.Studio, new SocialPostQuery(), default);
        Assert.False(listed.Items.Single(i => i.Id == partly.Id).CanRetry);
    }

    [Fact]
    public async Task RetryAsync_APostThatIsNotFailedIsRefused_AndAnUnknownPostIsNotFound()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var published = await PostAsync(f, SocialPostStatus.Published, "facebook", DateTime.UtcNow.AddHours(-1), publishedAt: DateTime.UtcNow);

        var error = await Assert.ThrowsAsync<DomainConflictException>(() =>
            f.Social.RetryAsync(f.Scope, f.Studio, published.Id, new RetrySocialRequest(), "host", default));
        Assert.Equal("marketing_social_not_retryable", error.Code);
        var missing = await Assert.ThrowsAsync<NotFoundException>(() =>
            f.Social.RetryAsync(f.Scope, f.Studio, Guid.NewGuid(), new RetrySocialRequest(), "host", default));
        Assert.Equal("marketing_social_post_not_found", missing.Code);
    }

    [Fact]
    public async Task RescheduleAsync_MovesAScheduledPost_AndQueuesItsJobAtTheNewTime()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var at = DateTime.UtcNow.AddDays(2);
        var post = (await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["facebook"], at), "host", default)).Post!;
        var next = DateTime.SpecifyKind(DateTime.UtcNow.AddDays(3), DateTimeKind.Unspecified);

        var moved = await f.Social.RescheduleAsync(f.Scope, f.Studio, post.Id, new RescheduleSocialRequest(next), default);

        Assert.Equal(DateTime.SpecifyKind(next, DateTimeKind.Utc), moved.ScheduledAt);
        Assert.Equal(nameof(SocialPostStatus.Scheduled), moved.Status);
        f.Jobs.Verify(j => j.Create(It.IsAny<Job>(), It.Is<ScheduledState>(s => s.EnqueueAt == DateTime.SpecifyKind(next, DateTimeKind.Utc))), Times.Once);
        Assert.Equal(DateTimeKind.Utc, (await f.Db.MarketingSocialPosts.SingleAsync()).ScheduledAt!.Value.Kind);
    }

    [Fact]
    public async Task RescheduleAsync_IsRefusedForAPostThatLeftOrIsAboutToLeave_AndForATimeInThePast()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var published = await PostAsync(f, SocialPostStatus.Published, "facebook", DateTime.UtcNow.AddHours(-2), publishedAt: DateTime.UtcNow);
        var imminent = await PostAsync(f, SocialPostStatus.Scheduled, "facebook", DateTime.UtcNow.AddHours(-1), scheduledAt: DateTime.UtcNow.AddMinutes(1));
        var later = new RescheduleSocialRequest(DateTime.UtcNow.AddDays(1));

        foreach (var id in new[] { published.Id, imminent.Id })
        {
            var error = await Assert.ThrowsAsync<DomainConflictException>(() => f.Social.RescheduleAsync(f.Scope, f.Studio, id, later, default));
            Assert.Equal("marketing_social_not_reschedulable", error.Code);
        }

        var past = await Assert.ThrowsAsync<DomainRuleException>(() =>
            f.Social.RescheduleAsync(f.Scope, f.Studio, imminent.Id, new RescheduleSocialRequest(DateTime.UtcNow.AddMinutes(-5)), default));
        Assert.Equal("invalid_schedule_time", past.Code);
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            f.Social.RescheduleAsync(f.Scope, f.Studio, imminent.Id, new RescheduleSocialRequest(null), default));
    }

    [Fact]
    public async Task APostThatDoesNotPublish_TellsTheHostWhoAskedForIt_OnlyWithTheSocialHubOn()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var post = (await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["facebook"], null), "host", default)).Post!;
        f.Publisher.Answers.Enqueue(new SocialPublishResult(null, [new("facebook", false, null, "meta_permission")], []));
        await f.Social.RunAsync(post.Id, default);

        f.Push.Verify(p => p.Enqueue($"social-post-failed:{post.Id:N}",
            It.Is<PushAudience>(a => a.Kind == PushAudienceKind.User),
            It.Is<PushNotificationPayload>(n => n.Type == PushTypes.SocialPostFailed && n.Body.Contains("Autunno"))), Times.Once);

        var off = new MarketingSocialService(f.Db, new SocialPublishers([f.Publisher], Options.Create(new SocialOptions { Provider = "fake" })),
            f.Jobs.Object, new MarketingContentStudioTests.Flags(FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingSocialPublishing),
            TimeProvider.System, NullLogger<MarketingSocialService>.Instance, push: f.Push.Object, configuration: CommercialTestWorkspace.Configuration);
        var second = (await off.RetryAsync(f.Scope, f.Studio, post.Id, new RetrySocialRequest(), "host", default)).Post!;
        f.Publisher.Answers.Enqueue(new SocialPublishResult(null, [new("facebook", false, null, "meta_permission")], []));
        await off.RunAsync(second.Id, default);
        f.Push.Verify(p => p.Enqueue(It.IsAny<string>(), It.IsAny<PushAudience>(), It.IsAny<PushNotificationPayload>()), Times.Once);
    }

    [Fact]
    public async Task LatestPostsAsync_GivesTheNewestPostOfEachContent()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        await PostAsync(f, SocialPostStatus.Failed, "facebook", DateTime.UtcNow.AddHours(-3));
        var newest = await PostAsync(f, SocialPostStatus.Scheduled, "facebook", DateTime.UtcNow.AddHours(-1), scheduledAt: DateTime.UtcNow.AddDays(1));

        var latest = await MarketingSocialService.LatestPostsAsync(f.Db, f.Scope.OrgId, [f.Asset.Id, Guid.NewGuid()], default);

        var only = Assert.Single(latest);
        Assert.Equal(newest.Id, only.Value.Id);
        Assert.Equal("Scheduled", only.Value.Status);
        Assert.Empty(await MarketingSocialService.LatestPostsAsync(f.Db, Guid.NewGuid(), [f.Asset.Id], default));
    }
}

public class MarketingLanguageGuardTests
{
    [Theory]
    [InlineData("Un post sulla vendemmia", "it", "it")]
    [InlineData("Scrivilo in inglese per i turisti americani", "it", "en")]
    [InlineData("Translate into German", "it", "de")]
    [InlineData("Traduci dall'italiano in francese", "it", "fr")]
    [InlineData("A post about the harvest", "en", "en")]
    [InlineData("", "xx", "it")]
    public void Requested_ReadsTheLanguageTheTextAsksFor(string text, string fallback, string expected) =>
        Assert.Equal(expected, MarketingLanguageGuard.Requested(text, fallback));

    [Fact]
    public void ForeignWords_FindsEnglishFillerInAnItalianText_ButNotNamesIdiomsOrHashtags()
    {
        Assert.Equal(["around"], MarketingLanguageGuard.ForeignWords("it", [], "Il plaid ti mette around le spalle"));
        Assert.Empty(MarketingLanguageGuard.ForeignWords("it", ["The Lake House"],
            "Benvenuti a The Lake House, il nostro bed and breakfast sul lago. #theweekend #foodandwine", "Prenota il weekend"));
        Assert.Equal(["della"], MarketingLanguageGuard.ForeignWords("en", [], "Enjoy the view della valle"));
        Assert.Empty(MarketingLanguageGuard.ForeignWords("de", [], "the and with"));
    }

    [Fact]
    public void Rule_NamesTheLanguageAndForbidsMixingIt()
    {
        var rule = MarketingLanguageGuard.Rule("en");
        Assert.Contains("Output language: English", rule);
        Assert.Contains("Never mix languages", rule);
        Assert.Contains("proper nouns", rule);
    }

    [Fact]
    public async Task GenerateAsync_AnItalianPostWithEnglishWordsIsAskedOnceMore_WithoutAnotherQuotaReservation()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        const string mixed = """{"subject":"Autunno","headline":"Ottobre","body":"Il plaid ti mette around le spalle.","callToAction":"Prenota","hashtags":[]}""";
        const string clean = """{"subject":"Autunno","headline":"Ottobre","body":"Il plaid ti avvolge le spalle.","callToAction":"Prenota","hashtags":[]}""";
        var ai = MarketingContentStudioTests.Ai(mixed, clean);
        var requests = new List<(AiRequest Request, string Key)>();
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((AiRequest r, AiModelTier _, string key, CancellationToken _) => requests.Add((r, key)))
            .ReturnsAsync(() => new AiGenerationResult(requests.Count == 1 ? mixed : clean, 1, 1, AiModelTier.Standard, false));
        var studio = MarketingContentStudioTests.Studio(seed.Db, ai.Object, FeatureFlags.MarketingContentStudio);

        var asset = await studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(seed.Property.Id, seed.Segment.Id, "facebook", "Autunno"), default);

        Assert.Equal(2, requests.Count);
        Assert.Contains("Output language: Italian", requests[0].Request.SystemPrompt);
        Assert.Contains("\"around\"", requests[1].Request.SystemPrompt);
        Assert.NotEqual(requests[0].Key, requests[1].Key);
        Assert.Equal("Il plaid ti avvolge le spalle.", MarketingStudio.CreativeOf(asset).Body);
    }

    [Fact]
    public async Task GenerateAsync_ABriefInEnglishGetsAnEnglishPrompt_AndACleanAnswerIsAskedOnce()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        const string english = """{"subject":"Autumn","headline":"October","body":"Harvest days and a warm fire are waiting for you.","callToAction":"Book","hashtags":[]}""";
        var requests = new List<AiRequest>();
        var ai = MarketingContentStudioTests.Ai(english);
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((AiRequest r, AiModelTier _, string _, CancellationToken _) => requests.Add(r))
            .ReturnsAsync(new AiGenerationResult(english, 1, 1, AiModelTier.Standard, false));
        var studio = MarketingContentStudioTests.Studio(seed.Db, ai.Object, FeatureFlags.MarketingContentStudio);

        await studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(seed.Property.Id, seed.Segment.Id, "facebook", "Post in inglese sulla vendemmia"), default);

        var request = Assert.Single(requests);
        Assert.Contains("Output language: English", request.SystemPrompt);
    }
}
