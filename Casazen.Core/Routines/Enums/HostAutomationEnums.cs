namespace Casazen.Core.Routines.Enums;

public enum HostAutomationKind
{
    Balances = 1,
    GuestDocuments = 2,
    OwnerDocuments = 3,
    BookingRequests = 4,
}

public enum HostAutomationMode
{
    Automatic = 1,
    Prepare = 2,
    Trial = 3,
}

public enum BookingRequestCondition
{
    AllChecks = 1,
    FreeDates = 2,
    Any = 3,
}

public enum HostAutomationOutcome
{
    Running = 0,
    Sent = 1,
    Prepared = 2,
    Accepted = 3,
    LeftToHost = 4,
    Skipped = 5,
    Failed = 6,
    Trial = 7,
}
