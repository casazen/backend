namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Face comparison outcome (NF-11, ADR-013-R5). The three levels come from the two configurable thresholds:
/// Accept (high confidence), Escalate (uncertain - operator verification), Reject (retry, then operator).
/// </summary>
public enum BiometricOutcome
{
    Accept,
    Escalate,
    Reject,
}

public enum IdentityDecisionMode
{
    Legacy = 0,

    Observation = 1,

    Automatic = 2,
}

public enum IdentityEvidenceKind
{
    DocumentPortrait = 0,

    Frame = 1,

    DocumentFront = 2,

    DocumentBack = 3,

    Selfie = 4,

    Other = 5,

    // The values read on the document, not a picture: never listed with the pictures nor cited by the register.
    DocumentReading = 6,
}

public enum IdentitySegmentMode
{
    Observation = 0,

    Automatic = 1,

    Suspended = 2,
}

public enum VerificationMethod
{
    Biometric = 1,

    Operator = 2,
}
