namespace Casazen.Core.Properties.Enums;

public enum AccessFieldType
{
    Secret,
    Text,
    Link,
    Number,
}

public enum AccessFieldVisibility
{
    Internal,
    VerifiedGuest,
    Public,
}

public enum AccessFieldTranslationStatus
{
    Written,
    AutoTranslated,
    ToReview,
    Missing,
}
