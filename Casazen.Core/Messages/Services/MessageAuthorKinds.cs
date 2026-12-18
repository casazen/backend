using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Messages.Services;

public enum MessageAuthorKind
{
    Guest,
    Person,
    Automatic,
    Assistant,
}

public static class MessageAuthorKinds
{
    public static MessageAuthorKind Of(MessageOrigin origin) => origin switch
    {
        MessageOrigin.Guest => MessageAuthorKind.Guest,
        MessageOrigin.Automation => MessageAuthorKind.Automatic,
        MessageOrigin.Assistant => MessageAuthorKind.Assistant,
        _ => MessageAuthorKind.Person,
    };
}
