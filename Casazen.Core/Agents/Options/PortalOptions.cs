namespace Casazen.Core.Agents.Options;

public sealed class PortalOptions
{
    public const string SectionName = "AgentPortals";

    /// <summary>32 bytes in base64 that encrypt what the clients entrust for their sites, on top of the encryption of the database. Without it nothing can be entrusted.</summary>
    public string? SecretKey { get; set; }

    /// <summary>The key before the last change: what it encrypted is still read, and written again with the new one.</summary>
    public string? PreviousSecretKey { get; set; }

    /// <summary>Lets the cards nobody tried with a real account be used, to try them. Never in production.</summary>
    public bool AllowUnverified { get; set; }

    public PortalBrowserOptions Browser { get; set; } = new();

    public PortalMailboxOptions Mailbox { get; set; } = new();

    public PortalSmsOptions Sms { get; set; } = new();

    /// <summary>How long the browser waits on the page of the code.</summary>
    public int CodeMinutes { get; set; } = 4;

    /// <summary>How long the flow waits for a code that arrives by itself before asking the person.</summary>
    public int CodeAwaitMinutes { get; set; } = 3;

    public int AssistedMinutes { get; set; } = 10;

    public int ReminderDays { get; set; } = 3;

    /// <summary>After how many hours without an answer the delegate is asked too.</summary>
    public int DelegateHours { get; set; } = 24;

    /// <summary>For how long after its end a consent can still be shown. One that is still given is never deleted. Zero keeps them all.</summary>
    public int ConsentProofDays { get; set; } = 3650;
}

public sealed class PortalBrowserOptions
{
    /// <summary>The address of the service of the isolated browser. Empty: every step on a site stops with a clear reason.</summary>
    public string? Url { get; set; }

    public string? Key { get; set; }
}

public sealed class PortalMailboxOptions
{
    /// <summary>The domain whose mail arrives at the webhook. Every connection has its own address in it.</summary>
    public string? Domain { get; set; }

    public string? WebhookSecret { get; set; }

    /// <summary>Reads the received messages: the webhook only says that one arrived.</summary>
    public string? ApiKey { get; set; }
}

public sealed class PortalSmsOptions
{
    /// <summary>The secret of the account of the provider, that signs its calls.</summary>
    public string? AuthToken { get; set; }

    /// <summary>The address the provider calls, exactly as configured there: it is part of the signature.</summary>
    public string? WebhookUrl { get; set; }

    public List<PortalSmsNumber> Numbers { get; set; } = [];
}

/// <summary>A number given to one organization: a code that arrives at it can only be theirs.</summary>
public sealed class PortalSmsNumber
{
    public string Number { get; set; } = string.Empty;

    public Guid OrgId { get; set; }
}
