using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Tests.Unit.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.External;

public class AiDocumentReviewerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] Everything =
        [CheckInPrefillFields.LastName, CheckInPrefillFields.FirstName, CheckInPrefillFields.Gender, CheckInPrefillFields.DateOfBirth,
         CheckInPrefillFields.BirthPlace, CheckInPrefillFields.Citizenship, CheckInPrefillFields.DocumentKind, CheckInPrefillFields.DocumentNumber,
         CheckInPrefillFields.IssuePlace];

    private static AiDocumentReviewer Reviewer(FakeAiProvider provider) =>
        new(provider, NullLogger<AiDocumentReviewer>.Instance, new FixedTimeProvider(Now));

    private static MemoryStream Picture() => new(TestImages.Png(64, 40, seed: 3));

    [Fact]
    public async Task ReviewAsync_ProviderAnswersValidValues_FillsThemNormalised()
    {
        var provider = new FakeAiProvider("""
            ```json
            {"lastName":"rossi","firstName":"Mario","gender":"M","dateOfBirth":"1980-03-12","birthPlace":"Roma","citizenship":"ita",
             "documentKind":"identitycard","documentNumber":"ca 12345 bb","issuePlace":"Roma"}
            ```
            """);

        var review = await Reviewer(provider).ReviewAsync(Picture(), Everything);

        Assert.Equal(Everything.OrderBy(x => x), review.Filled.OrderBy(x => x));
        Assert.Equal("ROSSI", review.Fields!.LastName);
        Assert.Equal("Male", review.Fields.Gender);
        Assert.Equal("1980-03-12", review.Fields.DateOfBirth);
        Assert.Equal("ITA", review.Fields.Citizenship);
        Assert.Equal("IdentityCard", review.Fields.DocumentKind);
        Assert.Equal("CA12345BB", review.Fields.DocumentNumber);
    }

    [Fact]
    public async Task ReviewAsync_ValuesOutsideTheirFormat_AreDropped()
    {
        var provider = new FakeAiProvider(
            """{"lastName":"R0SSI 99","firstName":"","gender":"X","dateOfBirth":"2090-01-01","citizenship":"ITALIA","documentKind":"Passaporto","documentNumber":"12"}""");

        var review = await Reviewer(provider).ReviewAsync(Picture(), Everything);

        Assert.Empty(review.Filled);
        Assert.Null(review.Fields);
    }

    [Fact]
    public async Task ReviewAsync_AKeyThatWasNotAsked_IsIgnored()
    {
        var provider = new FakeAiProvider("""{"lastName":"ROSSI","firstName":"MARIO"}""");

        var review = await Reviewer(provider).ReviewAsync(Picture(), [CheckInPrefillFields.FirstName]);

        Assert.Equal([CheckInPrefillFields.FirstName], review.Filled);
        Assert.Null(review.Fields!.LastName);
    }

    [Fact]
    public async Task ReviewAsync_TheProviderDidNotReceiveThePicture_FillsNothing()
    {
        var provider = new FakeAiProvider("""{"lastName":"ROSSI"}""") { ImagesRead = 0 };

        var review = await Reviewer(provider).ReviewAsync(Picture(), Everything);

        Assert.Empty(review.Filled);
    }

    [Fact]
    public async Task ReviewAsync_AStubProvider_FillsNothing()
    {
        var provider = new FakeAiProvider("""{"lastName":"ROSSI"}""") { ProviderConfigured = false };

        Assert.Empty((await Reviewer(provider).ReviewAsync(Picture(), Everything)).Filled);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(AiBudgetExceededException))]
    public async Task ReviewAsync_TheProviderFails_FillsNothingAndDoesNotThrow(Type failure)
    {
        var provider = new FakeAiProvider("") { Failure = (Exception)Activator.CreateInstance(failure)! };

        Assert.Empty((await Reviewer(provider).ReviewAsync(Picture(), Everything)).Filled);
    }

    [Fact]
    public async Task ReviewAsync_AnswerThatIsNotJson_FillsNothing()
    {
        Assert.Empty((await Reviewer(new FakeAiProvider("I cannot read this")).ReviewAsync(Picture(), Everything)).Filled);
    }

    [Fact]
    public async Task ReviewAsync_TheRequest_CarriesThePictureAndOnlyTheKeysAskedAndNeverCachesIt()
    {
        var provider = new FakeAiProvider("{}");

        await Reviewer(provider).ReviewAsync(Picture(), [CheckInPrefillFields.DateOfBirth, CheckInPrefillFields.Gender]);
        await Reviewer(provider).ReviewAsync(Picture(), [CheckInPrefillFields.DateOfBirth, CheckInPrefillFields.Gender]);

        Assert.Equal(2, provider.Requests.Count);
        var request = provider.Requests[0];
        Assert.Single(request.Images);
        Assert.Equal("image/png", request.Images[0].MediaType);
        Assert.Contains("dateOfBirth", request.Prompt);
        Assert.Contains("gender", request.Prompt);
        Assert.DoesNotContain("lastName", request.Prompt);
        Assert.NotEqual(provider.CacheKeys[0], provider.CacheKeys[1]);
    }

    [Fact]
    public async Task ReviewAsync_NothingMissing_DoesNotCallTheProvider()
    {
        var provider = new FakeAiProvider("{}");

        await Reviewer(provider).ReviewAsync(Picture(), []);

        Assert.Empty(provider.Requests);
    }

    [Fact]
    public void FillMissing_KeepsWhatTheLocalReadingGave()
    {
        var local = new CheckInDocumentFields("MARIO", null, null, null, null, null, null, null, null, null, null);
        var review = new DocumentAiReview(
            new CheckInDocumentFields("LUIGI", "ROSSI", "Male", null, null, null, null, null, null, null, null),
            [CheckInPrefillFields.FirstName, CheckInPrefillFields.LastName, CheckInPrefillFields.Gender]);

        var merged = review.FillMissing(local)!;

        Assert.Equal("MARIO", merged.FirstName);
        Assert.Equal("ROSSI", merged.LastName);
        Assert.Equal("Male", merged.Gender);
    }

    [Fact]
    public void ToString_LeavesTheValuesOut()
    {
        var review = new DocumentAiReview(new CheckInDocumentFields("MARIO", "ROSSI", null, null, null, null, null, null, null, null, null), [CheckInPrefillFields.LastName]);

        Assert.DoesNotContain("ROSSI", review.ToString());
    }

    private sealed class FakeAiProvider(string content) : IAiProvider
    {
        public bool ProviderConfigured { get; init; } = true;

        public int ImagesRead { get; init; } = 1;

        public Exception? Failure { get; init; }

        public List<AiRequest> Requests { get; } = [];

        public List<string> CacheKeys { get; } = [];

        public Task<AiGenerationResult> GenerateAsync(string prompt, AiModelTier tier, string cacheKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("the reviewer sends the picture with the request");

        public Task<AiGenerationResult> GenerateAsync(AiRequest request, AiModelTier tier, string cacheKey, CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
                throw Failure;

            Requests.Add(request);
            CacheKeys.Add(cacheKey);
            return Task.FromResult(new AiGenerationResult(content, 10, 10, tier, false, ProviderConfigured, ImagesRead));
        }
    }

    [Theory]
    [InlineData("{\"same\": true}", true)]
    [InlineData("{\"same\": false}", false)]
    [InlineData("{\"same\": \"true\"}", false)]
    [InlineData("yes", false)]
    [InlineData(null, false)]
    public void SameGuestOf_OnlyAJsonTrueCountsAsTheSameGuest(string? answer, bool expected) =>
        Assert.Equal(expected, AiDocumentReviewer.SameGuestOf(answer));
}
