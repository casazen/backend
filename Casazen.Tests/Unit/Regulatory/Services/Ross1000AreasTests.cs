using Casazen.Infrastructure.Ross1000;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory.Services;

public sealed class Ross1000AreasTests
{
    private static Ross1000Areas Areas(params (string Key, string Value)[] settings) => Ross1000Areas.From(new ConfigurationBuilder()
        .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create("Ross1000:Areas:" + s.Key, (string?)s.Value))).Build());

    [Fact]
    public void Official_OnlyComoIsVerified()
    {
        Assert.Equal("013", Assert.Single(Ross1000Areas.Official, a => a.Status == Ross1000AreaStatus.Verified).Key);
        Assert.Equal(Ross1000Areas.Official.Count, Ross1000Areas.Official.Select(a => a.Key).Distinct().Count());
        Assert.All(Ross1000Areas.Official, a =>
        {
            Assert.StartsWith("https://", a.Source);
            Assert.Equal(a.Status == Ross1000AreaStatus.NoAddress, a.Address is null);
            Assert.True(a.Address is null || a.Address.Scheme == Uri.UriSchemeHttps);
        });
    }

    [Theory]
    [InlineData("013075", "03", Ross1000AreaStatus.Verified)]
    [InlineData("015146", "03", Ross1000AreaStatus.ToVerify)]
    [InlineData("014061", "03", Ross1000AreaStatus.NoAddress)]
    [InlineData("037006", "08", Ross1000AreaStatus.ToVerify)]
    [InlineData("048017", "09", Ross1000AreaStatus.ToVerify)]
    public void Find_TheProvinceWinsOverItsRegion(string comune, string region, Ross1000AreaStatus expected) =>
        Assert.Equal(expected, Areas().Find(comune, region)!.Status);

    [Theory]
    [InlineData("050026", "09")]
    [InlineData("063049", "15")]
    [InlineData("037006", null)]
    [InlineData(null, null)]
    public void Find_ATerritoryWithoutAnOfficialAddressHasNoArea(string? comune, string? region) =>
        Assert.Null(Areas().Find(comune, region));

    [Fact]
    public void From_ARegionIsVerifiedOnlyWhenTheConfigurationSaysSo()
    {
        var area = Areas(("08:Status", "Verified"), ("08:CheckedOn", "2027-01-15")).Find("037006", "08")!;
        Assert.Equal(Ross1000AreaStatus.Verified, area.Status);
        Assert.Equal(new DateOnly(2027, 1, 15), area.CheckedOn);
        Assert.Equal("datiturismo.regione.emilia-romagna.it", area.Address!.Host);
    }

    [Theory]
    [InlineData("08:Address", "http://datiturismo.regione.emilia-romagna.it/ws/checkinV2", Ross1000AreaStatus.NoAddress)]
    [InlineData("08:Address", "https://user:secret@datiturismo.regione.emilia-romagna.it/ws", Ross1000AreaStatus.NoAddress)]
    [InlineData("08:Layout", "3.0", Ross1000AreaStatus.ToVerify)]
    public void From_AnUnsafeAddressOrAnUnknownLayoutNeverSends(string key, string value, Ross1000AreaStatus expected) =>
        Assert.Equal(expected, Areas(("08:Status", "Verified"), (key, value)).Find("037006", "08")!.Status);

    [Fact]
    public void From_ANewAddressMustBeVerifiedAgain() =>
        Assert.Equal(Ross1000AreaStatus.ToVerify, Areas(("013:Address", "https://example.gov.it/ws/checkinV2")).Find("013075", "03")!.Status);
}
