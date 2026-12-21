using Casazen.Core.Entities.Enums;
using Casazen.Core.Messages.Services;
using Xunit;

namespace Casazen.Tests.Unit.Messages;

public class MessageAuthorKindsTests
{
    [Theory]
    [InlineData(MessageOrigin.Guest, MessageAuthorKind.Guest)]
    [InlineData(MessageOrigin.Person, MessageAuthorKind.Person)]
    [InlineData(MessageOrigin.Automation, MessageAuthorKind.Automatic)]
    [InlineData(MessageOrigin.Assistant, MessageAuthorKind.Assistant)]
    public void Of_MapsTheOrigin(MessageOrigin origin, MessageAuthorKind expected) => Assert.Equal(expected, MessageAuthorKinds.Of(origin));
}
