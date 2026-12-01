using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CheckInDocumentAiReaderTests
{
    [Fact]
    public async Task ReadPairAsync_SendsFrontAndBackInOrderAndReturnsFieldsForReview()
    {
        byte[] frontBytes = [0xff, 0xd8, 0xff, 1];
        byte[] backBytes = [0xff, 0xd8, 0xff, 2];
        var provider = new Mock<IAiProvider>(MockBehavior.Strict);
        provider.Setup(ai => ai.GenerateAsync(
                It.Is<AiRequest>(request => request.Images.Count == 2
                    && request.Images[0].Data.SequenceEqual(frontBytes)
                    && request.Images[1].Data.SequenceEqual(backBytes)),
                AiModelTier.Economy, "checkin-document", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult(
                """{"firstName":"Mario","lastName":"Rossi","documentNumber":"CA123456","issuePlace":"Roma"}""",
                0, 0, AiModelTier.Economy, FromCache: false, ImagesRead: 2));
        var reader = new CheckInDocumentAiReader(provider.Object, TimeProvider.System,
            NullLogger<CheckInDocumentAiReader>.Instance, Mock.Of<IMrzExtractionService>(), Mock.Of<IDocumentOcrService>());
        using var front = new MemoryStream(frontBytes);
        using var back = new MemoryStream(backBytes);

        var result = await reader.ReadPairAsync(front, back);

        Assert.True(result.Read);
        Assert.NotNull(result.Fields);
        Assert.Equal("CA123456", result.Fields.DocumentNumber);
        Assert.Equal("Roma", result.Fields.IssuePlace);
        provider.VerifyAll();
    }
}
