namespace Casazen.Core.Pricing.Enums;

/// <summary>What the revenue strategy of the organization did to one night of a change an agent prepared.</summary>
public enum RevenueHold
{
    None,

    /// <summary>The change stopped at a limit.</summary>
    Limited,

    /// <summary>The night stays as it is: a period of the strategy, or a gap shorter than the minimum stay it allows.</summary>
    LeftOut,
}
