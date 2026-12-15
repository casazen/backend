namespace Casazen.Core.Entities.Enums;

public enum CondominiumAdvanceMode
{
    FixedContractAmount = 0,

    BudgetAllocation = 1,

    None = 2,

    NeedsReview = 3,
}

public enum CondominiumExpenseNature
{
    Ordinary = 0,
    Extraordinary = 1,
    Unknown = 2,
}

public enum CondominiumImportStatus
{
    Staged = 0,
    Confirmed = 1,
}

public enum CondominiumPeriodStatus
{
    Draft = 0,
    BudgetApproved = 1,
    FinalStatementReceived = 2,
    Closed = 3,
    Reopened = 4,
}
