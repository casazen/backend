using Casazen.Core.GuestPortal;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public class GuestGuideLayoutTests
{
    [Fact]
    public void IsValid_ValidatesRemoteMediaAndSectionBoundaries()
    {
        var section = new GuestGuideSection(Guid.NewGuid(), "Video", null);
        var file = new GuestGuideMedia(Guid.NewGuid(), "wifi", "Router.png", "image/png");
        GuestGuideContent Guide(GuestGuideRun run) => new([section], [file])
        {
            Layout = new() { [section.Id.ToString()] = [new("paragraph", [run])] },
        };

        Assert.True(Guide(new(Src: "https://media.example.org/watch.mp4", Kind: "video")).IsValid());
        Assert.False(Guide(new(Src: "data:text/html,contents", Kind: "image")).IsValid());
        Assert.False(Guide(new(Src: "https://user:pass@media.example.org/file", Kind: "image")).IsValid());
        Assert.False(Guide(new(File: file.Id)).IsValid());
    }
}
