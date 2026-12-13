using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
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

public class MarketingSocialPublishingTests
{
    private static readonly string[] AllFlags =
        [FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingSocialPublishing];

    private sealed class FakePublisher : ISocialPublisher, IHostedSocialLink
    {
        public List<SocialAccount> Linked { get; } = [new("instagram", "Villa Aurora", "villa.aurora", null), new("facebook", "Villa Aurora", null, null)];
        public Queue<SocialPublishResult> Answers { get; } = new();
        public List<(string ProfileKey, SocialPublishRequest Request)> Sent { get; } = [];
        public string Name => "fake";
        public bool IsConfigured => true;
        public IReadOnlyList<string> Platforms => ["instagram", "facebook", "linkedin"];

        public Task<SocialProfile> CreateProfileAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SocialProfile("profile-" + title, "ref"));

        public Task<Uri> LinkUrlAsync(string profileKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Uri("https://link.example.org/" + profileKey));

        public Task<IReadOnlyList<SocialAccount>> AccountsAsync(SocialCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SocialAccount>>(Linked);

        public Task<SocialPublishResult> PublishAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
            CancellationToken cancellationToken = default)
        {
            Sent.Add((credential.Secret, request));
            return Task.FromResult(Answers.Dequeue());
        }
    }

    internal static SocialPublishers Publishers(params ISocialPublisher[] all) =>
        new(all, Options.Create(new SocialOptions { Provider = all[0].Name }));

    private sealed record Fixture(AppDbContext Db, MarketingStudio Studio, MarketingSocialService Social, FakePublisher Publisher,
        Mock<IBackgroundJobClient> Jobs, HostScope Scope, MarketingAsset Asset);

    private static async Task<Fixture> ArrangeAsync(bool connect = true, params string[] flags)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var copy = """{"subject":"Autunno","headline":"Ottobre","body":"Vendemmia e camino.","callToAction":"Prenota","hashtags":["Lucca"]}""";
        var studio = MarketingContentStudioTests.Studio(seed.Db, MarketingContentStudioTests.Ai(copy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "instagram", "Vendemmia"), default);
        var publisher = new FakePublisher();
        var jobs = new Mock<IBackgroundJobClient>();
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job");
        var social = new MarketingSocialService(seed.Db, Publishers(publisher), jobs.Object,
            new MarketingContentStudioTests.Flags(flags.Length == 0 ? AllFlags : flags), TimeProvider.System, NullLogger<MarketingSocialService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        if (connect) await social.ConnectAsync(scope, "host", default);
        return new Fixture(seed.Db, studio, social, publisher, jobs, scope, asset);
    }

    [Fact]
    public async Task ConnectingIsForTheWholeOrganizationAndNamesItByIdOnly()
    {
        var f = await ArrangeAsync(connect: false);
        await using var _ = f.Db;
        var forbidden = await Assert.ThrowsAsync<DomainForbiddenException>(() => f.Social.ConnectAsync(f.Scope with { OwnerId = "host" }, "host", default));
        Assert.Equal("marketing_social_org_only", forbidden.Code);

        var connect = await f.Social.ConnectAsync(f.Scope, "host", default);
        var connection = await f.Db.MarketingSocialConnections.SingleAsync();
        Assert.Equal($"profile-casazen-{f.Scope.OrgId:N}", connection.ProfileKey);
        Assert.Equal("fake", connection.Provider);
        Assert.Equal("popup", connect.Mode);
        Assert.EndsWith(connection.ProfileKey, connect.Url);
        var status = await f.Social.StatusAsync(f.Scope, refresh: true, default);
        Assert.True(status.Connected);
        Assert.Equal(["instagram", "facebook"], status.Accounts.Select(a => a.Platform));
    }

    [Fact]
    public async Task PublishingFreezesTheContentApprovesItAndQueuesOneJob()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var response = await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["instagram", "facebook"], null), "host", default);
        var view = response.Post!;

        Assert.Equal("publishing", response.Outcome);
        Assert.Null(response.AuthorizeUrl);
        Assert.Equal(nameof(SocialPostStatus.Publishing), view.Status);
        Assert.NotNull(f.Asset.ApprovedAt);
        var post = await f.Db.MarketingSocialPosts.SingleAsync();
        Assert.Equal(f.Asset.Body, post.Caption);
        Assert.Equal(MarketingStudio.CreativeOf(f.Asset).Media, JsonSerializer.Deserialize<List<string>>(post.MediaUrlsJson));
        f.Jobs.Verify(j => j.Create(It.Is<Job>(job => job.Method.Name == "PublishAsync"), It.IsAny<EnqueuedState>()), Times.Once);

        var again = await Assert.ThrowsAsync<DomainConflictException>(() =>
            f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(null, null), "host", default));
        Assert.Equal("marketing_asset_scheduled", again.Code);
        var frozen = await Assert.ThrowsAsync<DomainConflictException>(() =>
            f.Studio.UpdateContentAsync(f.Scope, f.Asset.Id, new ContentEdit("Nuovo", MarketingStudio.CreativeOf(f.Asset)), "host", default));
        Assert.Equal("marketing_asset_scheduled", frozen.Code);
    }

    [Theory]
    [InlineData("linkedin", "marketing_social_not_linked")]
    [InlineData("tiktok", "marketing_social_platform_invalid")]
    public async Task PublishingNeedsALinkedSupportedNetwork(string platform, string code)
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest([platform], null), "host", default));
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public async Task InstagramNeedsAPhotoAndTheScheduleMustBeAhead()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var noPhoto = await Assert.ThrowsAsync<DomainRuleException>(async () =>
        {
            await f.Studio.UpdateContentAsync(f.Scope, f.Asset.Id, new ContentEdit("Titolo", MarketingStudio.CreativeOf(f.Asset) with { MediaUrls = [] }), "host", default);
            await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["instagram"], null), "host", default);
        });
        Assert.Equal("marketing_social_media_required", noPhoto.Code);

        var past = await Assert.ThrowsAsync<DomainRuleException>(() => f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id,
            new PublishSocialRequest(["facebook"], DateTime.UtcNow.AddMinutes(-5)), "host", default));
        Assert.Equal("invalid_schedule_time", past.Code);

        var at = DateTime.UtcNow.AddDays(2);
        var view = (await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["facebook"], at), "host", default)).Post!;
        Assert.Equal(nameof(SocialPostStatus.Scheduled), view.Status);
        f.Jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<ScheduledState>()), Times.Once);
    }

    [Fact]
    public async Task TheJobPublishesOnceWithThePostAsIdempotencyKeyAndRecordsEachNetwork()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var view = (await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["instagram", "facebook"], null), "host", default)).Post!;
        f.Publisher.Answers.Enqueue(SocialPublishResult.AllPending(["instagram", "facebook"]));
        f.Publisher.Answers.Enqueue(new SocialPublishResult("ays-1",
            [new("instagram", true, "https://instagram.com/p/1", null), new("facebook", false, null, "ayrshare_156")], []));

        Assert.True((await f.Social.RunAsync(view.Id, default)).RunAgain);
        Assert.False((await f.Social.RunAsync(view.Id, default)).RunAgain);
        Assert.False((await f.Social.RunAsync(view.Id, default)).RunAgain);

        Assert.Equal(2, f.Publisher.Sent.Count);
        Assert.All(f.Publisher.Sent, s => Assert.Equal(view.Id.ToString("N"), s.Request.IdempotencyKey));
        var post = await f.Db.MarketingSocialPosts.SingleAsync();
        Assert.Equal(SocialPostStatus.PartiallyPublished, post.Status);
        Assert.Equal("ayrshare_156", post.Error);
        Assert.NotNull(post.PublishedAt);
        var listed = Assert.Single(await f.Social.PostsAsync(f.Scope, f.Studio, f.Asset.Id, default));
        Assert.Equal("https://instagram.com/p/1", listed.Results.Single(r => r.Success).PostUrl);
    }

    [Fact]
    public async Task APostWhoseModuleWasSwitchedOffOrThatKeptFailingIsMarkedFailed()
    {
        var f = await ArrangeAsync();
        await using var _ = f.Db;
        var view = (await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["facebook"], null), "host", default)).Post!;
        await f.Social.GiveUpAsync(view.Id, default);
        var post = await f.Db.MarketingSocialPosts.SingleAsync();
        Assert.Equal(SocialPostStatus.Failed, post.Status);
        Assert.Equal("marketing_social_provider_error", post.Error);

        var off = new MarketingSocialService(f.Db, Publishers(f.Publisher), f.Jobs.Object, new MarketingContentStudioTests.Flags(FeatureFlags.CrmMarketing),
            TimeProvider.System, NullLogger<MarketingSocialService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        var second = (await f.Social.PublishAsync(f.Scope, f.Studio, f.Asset.Id, new PublishSocialRequest(["facebook"], null), "host", default)).Post!;
        Assert.False((await off.RunAsync(second.Id, default)).RunAgain);
        Assert.Empty(f.Publisher.Sent);
        Assert.Equal("marketing_social_disabled", (await f.Db.MarketingSocialPosts.SingleAsync(p => p.Id == second.Id)).Error);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return answer(request);
        }
    }

    private static (AyrshareSocialPublisher Publisher, Handler Handler) Ayrshare(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var handler = new Handler(answer);
        var options = Options.Create(new SocialPublishingOptions { ApiKey = "platform-key", BaseUrl = "https://api.ayrshare.test/" });
        return (new AyrshareSocialPublisher(new HttpClient(handler), options, NullLogger<AyrshareSocialPublisher>.Instance), handler);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task AyrsharePostCarriesTheKeysAndReadsTheOutcomeOfEachNetwork()
    {
        var (publisher, handler) = Ayrshare(_ => Json(HttpStatusCode.BadRequest, """
            {"status":"error","posts":[{"id":"ays-9","postIds":[{"platform":"instagram","status":"success","postUrl":"https://instagram.com/p/9"}],
             "errors":[{"platform":"facebook","code":156,"message":"Il testo del post: dati che non devono finire nei log"}]}]}
            """));
        var result = await publisher.PublishAsync(new SocialCredential("org-profile", null, null),
            new SocialPublishRequest("Ciao", ["instagram", "facebook", "linkedin"], ["https://cdn.example.org/1.jpg"], "post-1"), NoProgress.Instance);

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal("Bearer platform-key", request.Headers.Authorization!.ToString());
        Assert.Equal("org-profile", request.Headers.GetValues("Profile-Key").Single());
        Assert.Equal("https://api.ayrshare.test/api/post", request.RequestUri!.ToString());
        using var sent = JsonDocument.Parse(body);
        Assert.Equal("post-1", sent.RootElement.GetProperty("idempotencyKey").GetString());
        Assert.Equal("https://cdn.example.org/1.jpg", sent.RootElement.GetProperty("mediaUrls")[0].GetString());

        Assert.Empty(result.Pending);
        Assert.Equal("ays-9", result.ProviderPostId);
        Assert.True(result.Platforms.Single(p => p.Platform == "instagram").Success);
        Assert.Equal("ayrshare_156", result.Platforms.Single(p => p.Platform == "facebook").Error);
        Assert.Equal("no_answer", result.Platforms.Single(p => p.Platform == "linkedin").Error);
    }

    [Fact]
    public async Task AyrshareUnreachableIsTransientAndOtherCallsFailWithAShortCode()
    {
        var (down, _) = Ayrshare(_ => throw new HttpRequestException("down"));
        Assert.Equal(["facebook"], (await down.PublishAsync(new SocialCredential("p", null, null),
            new SocialPublishRequest("Ciao", ["facebook"], [], "k"), NoProgress.Instance)).Pending);

        var (refusing, _) = Ayrshare(_ => Json(HttpStatusCode.Forbidden, """{"status":"error","code":102}"""));
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => refusing.AccountsAsync(new SocialCredential("p", null, null)));
        Assert.Equal("marketing_social_provider_error", error.Code);

        var (unsafeLink, _) = Ayrshare(_ => Json(HttpStatusCode.OK, """{"status":"success","url":"http://link.example.org"}"""));
        await Assert.ThrowsAsync<DomainRuleException>(() => unsafeLink.LinkUrlAsync("p"));

        var (accounts, _) = Ayrshare(_ => Json(HttpStatusCode.OK, """
            {"activeSocialAccounts":["instagram","linkedin"],"displayNames":[{"platform":"instagram","displayName":"Villa","username":"villa"}]}
            """));
        var linked = await accounts.AccountsAsync(new SocialCredential("p", null, null));
        Assert.Equal("villa", linked.Single(a => a.Platform == "instagram").Username);
        Assert.Null(linked.Single(a => a.Platform == "linkedin").DisplayName);
    }

    internal sealed class NoProgress : ISocialPublishProgress
    {
        public static readonly NoProgress Instance = new();

        public string? Get(string platform) => null;

        public Task SaveAsync(string platform, string? stateJson, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
