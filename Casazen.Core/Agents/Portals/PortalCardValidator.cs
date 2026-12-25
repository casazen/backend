using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Portals;

/// <summary>What a card has to respect before the application uses it. A card with a problem stops the start-up of the catalogue, not a client in the middle of a filing.</summary>
public static partial class PortalCardValidator
{
    private const int MaxSteps = 40;

    private static readonly HashSet<string> FileTypes = new(StringComparer.Ordinal) { "pdf", "csv", "xml", "xlsx", "txt", "zip" };

    private static readonly HashSet<string> InputTypes = new(StringComparer.Ordinal) { "text", "number", "date" };

    public static IReadOnlyList<string> Check(PortalCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        var problems = new List<string>();
        void Add(string problem) => problems.Add($"{card.Key}: {problem}");

        if (!Key().IsMatch(card.Key) || card.Key.Length > Entities.PortalConnection.PortalKeyMaxLength)
            Add("key");
        if (Blank(card.Name) || Blank(card.Office))
            Add("name and office need both languages");
        if (card.Access.Count == 0 || card.Hosts.Count == 0)
            Add("access and hosts are needed");
        CheckHosts(card.Hosts, card.ResourceHosts, Add);
        if (card.SecretHosts.Any(host => !card.Hosts.Contains(host)))
            Add("a secret can only be typed on one of the hosts");
        if (card.SessionMinutes is < 1 or > 24 * 60)
            Add("sessionMinutes");

        CheckAddress(card, card.Login.Url, Add);
        if (card.Login.SignedIn.Count == 0)
            Add("login.signedIn");
        CheckLocators(card.Login.SignedIn.Concat(card.Login.Rejected).Concat(card.Login.Locked), Add);
        CheckSteps(card, card.Login.Steps, inLogin: true, "login", Add);
        CheckSteps(card, card.Login.Spid, inLogin: true, "login.spid", Add);

        var usesPassword = card.Access.Any(kind => kind is PortalAccessKind.Password or PortalAccessKind.OtpApp or PortalAccessKind.OtpEmail or PortalAccessKind.OtpSms);
        if (usesPassword && (card.SecretHosts.Count == 0 || card.Login.Rejected.Count == 0
                             || !card.Login.Steps.Any(step => step.Secret == PortalSecret.UserName) || !card.Login.Steps.Any(step => step.Secret == PortalSecret.Password)))
        {
            Add("an access with a password needs its two fields, where they can be typed and what a refusal looks like");
        }

        if (card.Access.Any(kind => kind is PortalAccessKind.OtpApp or PortalAccessKind.OtpEmail or PortalAccessKind.OtpSms) && card.Login.Code is null)
            Add("an access with a code needs login.code");
        CheckCode(card, card.Login.Code, "login.code", Add);
        if (card.Access.Contains(PortalAccessKind.SpidAutomatic) && card.Login.Spid.Count == 0)
            Add("login.spid");
        // Who takes back the automatic access goes on by themselves.
        if (card.Access.Contains(PortalAccessKind.SpidAutomatic) && !card.Access.Contains(PortalAccessKind.Assisted))
            Add("an automatic access needs the one of the person beside it");

        if (card.Houses is { } houses)
        {
            CheckSteps(card, houses.Steps, inLogin: false, "houses", Add);
            if (!houses.Steps.Any(step => step.Do == PortalStepAction.Table && step.As == houses.Table))
                Add("houses.table");
        }

        foreach (var twice in card.Operations.GroupBy(operation => operation.Key).Where(group => group.Count() > 1))
            Add($"operation {twice.Key} is there twice");
        foreach (var operation in card.Operations)
            CheckOperation(card, operation, Add);
        return problems;
    }

    public static IReadOnlyList<string> Check(SpidProviderCard provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var problems = new List<string>();
        void Add(string problem) => problems.Add($"{provider.Key}: {problem}");

        if (!Key().IsMatch(provider.Key) || string.IsNullOrWhiteSpace(provider.Name) || provider.Hosts.Count == 0 || provider.Choice.Count == 0)
            Add("key, name, hosts and choice are needed");
        CheckHosts(provider.Hosts, provider.ResourceHosts, Add);
        CheckLocators(provider.Choice, Add);
        if (provider.Automatic is not { } automatic)
            return problems;

        if (automatic.Asked.Count == 0 || automatic.Rejected.Count == 0 || automatic.Code is null
            || !automatic.Steps.Any(step => step.Secret == PortalSecret.UserName) || !automatic.Steps.Any(step => step.Secret == PortalSecret.Password))
        {
            Add("the automatic access needs its fields, its code and what a refusal looks like");
        }

        var card = new PortalCard { Key = provider.Key, Hosts = provider.Hosts };
        CheckSteps(card, automatic.Steps, inLogin: true, "automatic", Add);
        CheckSteps(card, automatic.Release, inLogin: true, "automatic.release", Add);
        CheckCode(card, automatic.Code, "automatic.code", Add);
        CheckLocators(automatic.Asked.Concat(automatic.Rejected).Concat(automatic.Locked).Concat(automatic.ReleaseAsked).Concat(automatic.AppAsked), Add);
        return problems;
    }

    private static void CheckOperation(PortalCard card, PortalOperation operation, Action<string> add)
    {
        var path = $"operations.{operation.Key}";
        if (!Key().IsMatch(operation.Key) || Blank(operation.Name))
            add($"{path}: key and name");
        if (operation.DueDay is < 1 or > 28 || (operation.DueDay is not null && operation.Period == PortalPeriodKind.None))
            add($"{path}: dueDay");
        if (operation.Inputs.Any(input => !Name().IsMatch(input.Key) || !InputTypes.Contains(input.Value.Type) || input.Value.MaxLength is < 1 or > 500))
            add($"{path}: inputs");
        CheckSteps(card, operation.Steps, inLogin: false, path, add);
        CheckPlaceholders(operation, path, add);
        CheckLocators(operation.Rejected, add);

        var finals = operation.Steps.Count(step => step.Final);
        if (operation.Kind == PortalOperationKind.Read)
        {
            if (finals > 0 || operation.Proof is not null || operation.Steps.Any(step => step.AcceptDialog))
                add($"{path}: a reading sends nothing and says yes to nothing");
            if (!operation.Steps.Any(step => step.Do is PortalStepAction.Read or PortalStepAction.Table or PortalStepAction.Download))
                add($"{path}: a reading reads something");
            return;
        }

        if (finals != 1 || operation.Proof is not { Done.Count: > 0, Missing.Count: > 0 } proof || operation.Rejected.Count == 0)
        {
            add($"{path}: a submit needs one final click, a proof for both answers and what a refusal looks like");
            return;
        }

        CheckSteps(card, proof.Steps, inLogin: false, $"{path}.proof", add);
        CheckLocators(proof.Done.Concat(proof.Missing), add);
        if (proof.Steps.Any(step => step.Final || step.AcceptDialog) || proof.Receipt is { Do: not PortalStepAction.Download })
            add($"{path}.proof: it only looks");
        if (proof.Receipt is { } receipt)
            CheckSteps(card, [receipt], inLogin: false, $"{path}.receipt", add);
    }

    private static void CheckCode(PortalCard card, PortalCodePage? code, string path, Action<string> add)
    {
        if (code is null)
            return;

        if (code.Asked.Count == 0 || code.Rejected.Count == 0 || code.Digits is < 4 or > 10 || !code.Steps.Any(step => step.Secret == PortalSecret.Code))
            add($"{path}: asked, rejected, digits and the field are needed");
        CheckSteps(card, code.Steps, inLogin: true, path, add);
        CheckLocators(code.Asked.Concat(code.Rejected), add);
    }

    private static void CheckSteps(PortalCard card, IReadOnlyList<PortalStep> steps, bool inLogin, string path, Action<string> add)
    {
        if (steps.Count > MaxSteps)
            add($"{path}: too many steps");
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var at = $"{path}[{i}]";
            CheckLocators(step.Target.Concat(step.Expect), add);
            if (step.Secret is not null && (!inLogin || step.Do != PortalStepAction.Fill || step.Value is not null))
                add($"{at}: a secret only fills a field of the access");
            if (step.Final && (inLogin || step.Do != PortalStepAction.Click))
                add($"{at}: only a click can send");
            if (step.FileTypes.Any(type => !FileTypes.Contains(type)) || (step.Do == PortalStepAction.Download && step.FileTypes.Count == 0))
                add($"{at}: fileTypes");
            switch (step.Do)
            {
                case PortalStepAction.Open:
                    CheckAddress(card, step.Url, problem => add($"{at}: {problem}"));
                    break;
                case PortalStepAction.Expect when step.Expect.Count == 0:
                    add($"{at}: expect");
                    break;
                case PortalStepAction.Fill when step.Secret is null && step.Value is null:
                case PortalStepAction.Select when step.Value is null:
                    add($"{at}: value");
                    break;
                case PortalStepAction.Read or PortalStepAction.Table or PortalStepAction.Download when !Name().IsMatch(step.As ?? string.Empty):
                    add($"{at}: as");
                    break;
            }

            if (step.Do is not (PortalStepAction.Open or PortalStepAction.Expect)
                && (step.Target.Count == 0 || string.IsNullOrWhiteSpace(step.About) || step.Target.Any(locator => !PortalLocatorKinds.OfAnElement.Contains(locator.By))))
            {
                add($"{at}: target and about");
            }
        }
    }

    private static void CheckPlaceholders(PortalOperation operation, string path, Action<string> add)
    {
        var steps = operation.Steps.Concat(operation.Proof?.Steps ?? []);
        foreach (var name in steps.SelectMany(step => new[] { step.Value, step.Url }.Concat(step.Target.Concat(step.Expect).SelectMany(locator => new[] { locator.Value, locator.Name })))
                     .Concat((operation.Proof?.Done ?? []).Concat(operation.Proof?.Missing ?? []).SelectMany(locator => new[] { locator.Value, locator.Name }))
                     .OfType<string>()
                     .SelectMany(PortalTemplate.Names)
                     .Distinct())
        {
            var known = name.StartsWith("input.", StringComparison.Ordinal) ? operation.Inputs.ContainsKey(name["input.".Length..])
                : name.StartsWith("house.", StringComparison.Ordinal) ? operation.PerHouse && name is "house.name" or "house.cin" or "house.code"
                : operation.Period != PortalPeriodKind.None && name is "period" or "period.year" or "period.month" or "period.monthName" or "period.quarter";
            if (!known)
                add($"{path}: nobody fills {{{name}}}");
        }
    }

    private static void CheckHosts(IReadOnlyList<string> hosts, IReadOnlyList<string> resources, Action<string> add)
    {
        foreach (var host in hosts.Concat(resources.Select(resource => resource.StartsWith("*.", StringComparison.Ordinal) ? resource[2..] : resource)))
        {
            if (host != host.ToLowerInvariant() || !host.Contains('.') || Uri.CheckHostName(host) != UriHostNameType.Dns)
                add($"host {host}");
        }
    }

    private static void CheckAddress(PortalCard card, string? url, Action<string> add)
    {
        // Only the made-up site of the tests has no certificate: its name ends in «.test», which nobody can register.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !card.Hosts.Contains(address.Host)
            || (address.Scheme != Uri.UriSchemeHttps && !address.Host.EndsWith(".test", StringComparison.Ordinal)))
        {
            add($"address {url}");
        }
    }

    private static void CheckLocators(IEnumerable<PortalLocator> locators, Action<string> add)
    {
        foreach (var locator in locators)
        {
            if (!PortalLocatorKinds.All.Contains(locator.By) || locator.By == PortalLocatorKinds.Ref || string.IsNullOrWhiteSpace(locator.Value))
                add($"locator {locator.By} {locator.Value}");
        }
    }

    private static bool Blank(AgentFlowText text) => string.IsNullOrWhiteSpace(text.It) || string.IsNullOrWhiteSpace(text.En);

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Key();

    [GeneratedRegex(@"^[a-z][A-Za-z0-9]{0,39}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
