namespace Casazen.Infrastructure.External.Meta;

public enum MetaErrorAction
{
    // The authorization is gone (revoked, expired, a lost role on the Page): the post fails and the host connects again.
    Reconnect,
    RateLimited,
    // Nothing is known: after a call that publishes, what was posted is checked before trying again.
    Temporary,
    Duplicate,
    NotReady,
    ContainerExpired,
    Failed,
}

public sealed record MetaErrorOutcome(string Code, MetaErrorAction Action);

public static class MetaErrorMap
{
    public static readonly MetaErrorOutcome Unknown = new("meta_temporary", MetaErrorAction.Temporary);

    public static MetaErrorOutcome Of(MetaGraphError? error)
    {
        if (error is null) return Unknown;
        var (code, sub) = (error.Code, error.Subcode);
        return (code, sub) switch
        {
            (190, 492) => new("meta_permission", MetaErrorAction.Reconnect),
            (190, _) or (102, _) => new("meta_token_invalid", MetaErrorAction.Reconnect),
            (4, 2207051) or (25, 2207050) or (368, _) => new("meta_policy_blocked", MetaErrorAction.Failed),
            (9, 2207042) => new("meta_daily_limit", MetaErrorAction.Failed),
            (9007, _) or (_, 2207027) => new("meta_not_ready", MetaErrorAction.NotReady),
            (24, 2207008) or (_, 2207020) => new("meta_container_expired", MetaErrorAction.ContainerExpired),
            (9004, _) or (_, 2207052) => new("meta_media_unreachable", MetaErrorAction.Failed),
            (36000, _) or (_, 2207004) => new("meta_media_too_large", MetaErrorAction.Failed),
            (36003, _) or (_, 2207009) => new("meta_media_ratio", MetaErrorAction.Failed),
            (36004, _) or (_, 2207010) => new("meta_caption_too_long", MetaErrorAction.Failed),
            (1609005, _) => new("meta_link_unreadable", MetaErrorAction.Failed),
            (4, _) or (17, _) or (32, _) or (341, _) or (613, _) or (80001, _) or (80002, _) => new("meta_rate_limited", MetaErrorAction.RateLimited),
            (10, _) or ( >= 200 and <= 299, _) => new("meta_permission", MetaErrorAction.Reconnect),
            (1, _) or (2, _) or (-1, _) or (_, 2207001) or (_, 2207032) => Unknown,
            (506, _) => new("meta_duplicate", MetaErrorAction.Duplicate),
            _ => new("meta_rejected", MetaErrorAction.Failed),
        };
    }
}
