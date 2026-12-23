using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class RequestPhotosTests
{
    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task AddRequestPhotoAsync_FromBothSides_EachSideSeesBoth()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(ServiceRequestStatus.Richiesto);

        await s.Service.AddRequestPhotoAsync(request.Id, RequestPhotoSide.Host, s.HostOrgId, Png(), " Rubinetto ");
        await s.Service.AddRequestPhotoAsync(request.Id, RequestPhotoSide.Supplier, s.SupplierOrgId, Png());

        var saved = await s.ReadAsync(request.Id);
        var photos = RequestPhotos.Read(saved.RequestPhotosJson);
        Assert.Equal([RequestPhotoSide.Host, RequestPhotoSide.Supplier], photos.Select(photo => photo.UploadedBy));
        Assert.Equal("Rubinetto", photos[0].Caption);
        Assert.Null(photos[1].Caption);
        Assert.All(photos, photo => Assert.StartsWith($"service-requests/{request.Id}/photos/", photo.Key));
        Assert.Equal("[]", saved.WorkPhotosJson);

        var content = await s.Service.OpenWorkPhotoAsync(saved, photos[0].Id);
        Assert.NotNull(content);
        await using (content.Content)
            Assert.Equal("image/png", content.ContentType);
    }

    [Theory]
    [InlineData(RequestPhotoSide.Host)]
    [InlineData(RequestPhotoSide.Supplier)]
    public async Task AddRequestPhotoAsync_OverTheLimitOfASide_Throws_AndTheOtherSideStillHasRoom(RequestPhotoSide side)
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(ServiceRequestStatus.Richiesto);
        Guid OrgOf(RequestPhotoSide who) => who == RequestPhotoSide.Host ? s.HostOrgId : s.SupplierOrgId;
        for (var i = 0; i < RequestPhotos.MaxPerSide; i++)
            await s.Service.AddRequestPhotoAsync(request.Id, side, OrgOf(side), Png());

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => s.Service.AddRequestPhotoAsync(request.Id, side, OrgOf(side), Png()));

        Assert.Equal(ServiceRequestErrorCodes.PhotoLimitReached, ex.Code);
        var other = side == RequestPhotoSide.Host ? RequestPhotoSide.Supplier : RequestPhotoSide.Host;
        await s.Service.AddRequestPhotoAsync(request.Id, other, OrgOf(other), Png());
    }

    [Theory]
    [InlineData(ServiceRequestStatus.PresoInCarico)]
    [InlineData(ServiceRequestStatus.Rifiutato)]
    [InlineData(ServiceRequestStatus.Completato)]
    public async Task AddRequestPhotoAsync_OnceAnswered_Throws(ServiceRequestStatus status)
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(status);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(
            () => s.Service.AddRequestPhotoAsync(request.Id, RequestPhotoSide.Host, s.HostOrgId, Png()));

        Assert.Equal(ServiceRequestErrorCodes.InvalidTransition, ex.Code);
        Assert.Equal(ServiceRequestErrorCodes.CannotAddRequestPhotosMessageKey, ex.MessageKey);
    }

    [Theory]
    [InlineData(RequestPhotoSide.Host)]
    [InlineData(RequestPhotoSide.Supplier)]
    public async Task AddRequestPhotoAsync_AnotherOrganization_FindsNothing(RequestPhotoSide side)
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(ServiceRequestStatus.Richiesto);
        var stranger = side == RequestPhotoSide.Host ? s.SupplierOrgId : s.HostOrgId;

        await Assert.ThrowsAnyAsync<Exception>(() => s.Service.AddRequestPhotoAsync(request.Id, side, stranger, Png()));

        Assert.Equal("[]", (await s.ReadAsync(request.Id)).RequestPhotosJson);
    }

    [Fact]
    public async Task AddRequestPhotoAsync_NotAnImage_Throws()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(ServiceRequestStatus.Richiesto);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(
            () => s.Service.AddRequestPhotoAsync(request.Id, RequestPhotoSide.Host, s.HostOrgId, File([1, 2, 3, 4])));

        Assert.Equal(ServiceRequestErrorCodes.PhotoInvalid, ex.Code);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData(" Sotto il lavello ", "Sotto il lavello")]
    [InlineData("riga\nnuova", "riganuova")]
    public void NormalizeCaption_KeepsPlainTextOnly(string? caption, string? expected) =>
        Assert.Equal(expected, RequestPhotos.NormalizeCaption(caption));

    [Fact]
    public void NormalizeCaption_TooLong_IsCut() =>
        Assert.Equal(RequestPhotos.CaptionMaxLength, RequestPhotos.NormalizeCaption(new string('a', 200))?.Length);

    private static IFormFile Png() => File(PngBytes);

    private static IFormFile File(byte[] bytes) =>
        new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "foto.png")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png",
        };
}
