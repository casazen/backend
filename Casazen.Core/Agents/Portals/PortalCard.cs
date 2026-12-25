using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Portals;

public enum PortalCardStatus
{
    /// <summary>Written from what is known of the site and never tried with a real account.</summary>
    ToVerify,

    Verified,
}

public enum PortalOperationKind
{
    Read,
    Submit,
}

public enum PortalPeriodKind
{
    None,
    Month,
    Quarter,
    Year,
}

public enum PortalStepAction
{
    Open,
    Click,
    Fill,
    Select,
    Check,
    Expect,
    Read,
    Table,
    Download,
}

public enum PortalSecret
{
    UserName,
    Password,
    Code,
}

/// <summary>All that CasaZen knows of one site: where it may go, how one signs in, and the operations tried on it. The procedure is here and not in the model.</summary>
public sealed record PortalCard
{
    public string Key { get; init; } = string.Empty;

    public int Version { get; init; } = 1;

    public PortalCardStatus Status { get; init; }

    public AgentFlowText Name { get; init; } = new(string.Empty, string.Empty);

    /// <summary>The body that runs the site: «la Regione».</summary>
    public AgentFlowText Office { get; init; } = new(string.Empty, string.Empty);

    /// <summary>Where the request for a user name is sent, when it is known.</summary>
    public string? OfficeEmail { get; init; }

    public string Country { get; init; } = "IT";

    /// <summary>The ISTAT codes of the regions it is for; empty for the whole country.</summary>
    public IReadOnlyList<string> Regions { get; init; } = [];

    public IReadOnlyList<PortalAccessKind> Access { get; init; } = [];

    public IReadOnlyList<string> Hosts { get; init; } = [];

    public IReadOnlyList<string> ResourceHosts { get; init; } = [];

    /// <summary>The only sites where the user name and the password of this portal may be typed.</summary>
    public IReadOnlyList<string> SecretHosts { get; init; } = [];

    /// <summary>How long an access stays good when the site does not end it first.</summary>
    public int SessionMinutes { get; init; } = 15;

    public PortalLogin Login { get; init; } = new();

    /// <summary>Reads the houses the account sees, to compare them with those of CasaZen.</summary>
    public PortalHouses? Houses { get; init; }

    public IReadOnlyList<PortalOperation> Operations { get; init; } = [];

    public PortalOperation? Operation(string? key) => Operations.FirstOrDefault(operation => operation.Key == key);
}

public sealed record PortalLogin
{
    public string Url { get; init; } = string.Empty;

    public IReadOnlyList<PortalLocator> SignedIn { get; init; } = [];

    public IReadOnlyList<PortalLocator> Rejected { get; init; } = [];

    public IReadOnlyList<PortalLocator> Locked { get; init; } = [];

    public IReadOnlyList<PortalStep> Steps { get; init; } = [];

    public PortalCodePage? Code { get; init; }

    /// <summary>From the first page to the list of the identity providers.</summary>
    public IReadOnlyList<PortalStep> Spid { get; init; } = [];
}

public sealed record PortalCodePage
{
    public IReadOnlyList<PortalLocator> Asked { get; init; } = [];

    public IReadOnlyList<PortalLocator> Rejected { get; init; } = [];

    /// <summary>Types the code and sends it. Before «Asked» there can be a page that asks how to receive it: that belongs to the steps of the access.</summary>
    public IReadOnlyList<PortalStep> Steps { get; init; } = [];

    public int Digits { get; init; } = 6;

    /// <summary>Who sends the messages with the code: an address or a domain, a number or a name.</summary>
    public IReadOnlyList<string> Senders { get; init; } = [];
}

public sealed record PortalHouses
{
    public IReadOnlyList<PortalStep> Steps { get; init; } = [];

    /// <summary>The key of the step whose table holds the houses.</summary>
    public string Table { get; init; } = string.Empty;
}

public sealed record PortalOperation
{
    public string Key { get; init; } = string.Empty;

    public PortalOperationKind Kind { get; init; }

    public AgentFlowText Name { get; init; } = new(string.Empty, string.Empty);

    public PortalPeriodKind Period { get; init; }

    /// <summary>The day by which it is due, in the month after the period.</summary>
    public int? DueDay { get; init; }

    /// <summary>What the flow has to give, by name. A name not listed here is refused.</summary>
    public IReadOnlyDictionary<string, PortalInput> Inputs { get; init; } = new Dictionary<string, PortalInput>();

    /// <summary>Repeated for every house, with its names and codes.</summary>
    public bool PerHouse { get; init; }

    public IReadOnlyList<PortalStep> Steps { get; init; } = [];

    /// <summary>Of a submit: tells whether it is already there. It runs before, so nothing is sent twice, and after, so nothing is believed without a look.</summary>
    public PortalProof? Proof { get; init; }

    public IReadOnlyList<PortalLocator> Rejected { get; init; } = [];
}

public sealed record PortalInput(string Type, int MaxLength = 200);

public sealed record PortalProof
{
    public IReadOnlyList<PortalStep> Steps { get; init; } = [];

    public IReadOnlyList<PortalLocator> Done { get; init; } = [];

    public IReadOnlyList<PortalLocator> Missing { get; init; } = [];

    /// <summary>The file that proves it, when the site gives one.</summary>
    public PortalStep? Receipt { get; init; }
}

public sealed record PortalStep
{
    public PortalStepAction Do { get; init; }

    /// <summary>What it is for, in English: the only description the model gets when the page changed.</summary>
    public string? About { get; init; }

    public string? Url { get; init; }

    public IReadOnlyList<PortalLocator> Target { get; init; } = [];

    /// <summary>A text with «{period.month}», «{period.year}», «{house.name}», «{house.cin}», «{house.code}», «{input.name}».</summary>
    public string? Value { get; init; }

    public PortalSecret? Secret { get; init; }

    /// <summary>What has to appear before going on.</summary>
    public IReadOnlyList<PortalLocator> Expect { get; init; } = [];

    /// <summary>The name of what a reading returns.</summary>
    public string? As { get; init; }

    public IReadOnlyList<string> FileTypes { get; init; } = [];

    /// <summary>The click that sends. It is never repaired and never repeated.</summary>
    public bool Final { get; init; }

    public bool AcceptDialog { get; init; }

    /// <summary>Skipped when its element is not there: the notice about cookies.</summary>
    public bool Optional { get; init; }

    public int? TimeoutSeconds { get; init; }
}

/// <summary>An identity provider: the sites a person signs in on with SPID, and how, when it can be done without them.</summary>
public sealed record SpidProviderCard
{
    public string Key { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public PortalCardStatus Status { get; init; }

    public IReadOnlyList<string> Hosts { get; init; } = [];

    public IReadOnlyList<string> ResourceHosts { get; init; } = [];

    /// <summary>The entry of this provider in the list of the portal.</summary>
    public IReadOnlyList<PortalLocator> Choice { get; init; } = [];

    /// <summary>Null when the provider only lets in who approves on their phone: then only the person can.</summary>
    public SpidAutomaticAccess? Automatic { get; init; }
}

public sealed record SpidAutomaticAccess
{
    /// <summary>What says that the user name is asked for.</summary>
    public IReadOnlyList<PortalLocator> Asked { get; init; } = [];

    public IReadOnlyList<PortalStep> Steps { get; init; } = [];

    public IReadOnlyList<PortalLocator> Rejected { get; init; } = [];

    public IReadOnlyList<PortalLocator> Locked { get; init; } = [];

    public PortalCodePage? Code { get; init; }

    /// <summary>The page where the person lets the provider give their data to the portal: the consent of the holder covers it.</summary>
    public IReadOnlyList<PortalLocator> ReleaseAsked { get; init; } = [];

    public IReadOnlyList<PortalStep> Release { get; init; } = [];

    /// <summary>The provider wants an approval in its app: the automatic access stops here.</summary>
    public IReadOnlyList<PortalLocator> AppAsked { get; init; } = [];
}
