using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Web.Agents.DTOs;

namespace Casazen.Web.Agents.Mapping;

public sealed class AgentPortalDtoMapper(AgentTexts texts, IPortalCatalog catalog, IPortalBrowser browser, PortalVault vault, IFeatureFlags featureFlags)
{
    public AgentPortalSitesDto Sites() => new(
        [.. catalog.Cards.Select(Site)],
        [.. catalog.SpidProviders.Select(provider => new AgentSpidProviderDto(provider.Key, provider.Name, provider.Automatic is not null && catalog.IsUsable(provider)))],
        new AgentPortalConsentsDto(
            new AgentPortalConsentDto(PortalConsent.CodesVersion, Text(PortalConsent.Texts[PortalConsent.CodesVersion])),
            new AgentPortalConsentDto(PortalConsent.SpidVersion, Text(PortalConsent.Texts[PortalConsent.SpidVersion]))),
        browser.IsConfigured && vault.IsReady,
        featureFlags.IsOn(FeatureFlags.AgentSpidAccess));

    public AgentPortalDto Portal(PortalConnectionView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        var (row, card) = (view.Connection, view.Card);
        return new AgentPortalDto(
            row.Id,
            row.PortalKey,
            texts.Pick(card?.Name) ?? row.PortalKey,
            row.Label,
            row.PropertyIds,
            AgentDtoMapper.NameOf(row.AccessKind),
            AgentDtoMapper.NameOf(row.Status),
            row.SessionExpiresAt,
            row.ConsentTextVersion,
            row.ConsentAt,
            row.LastCheckAt,
            row.LastErrorCode,
            row.LastErrorCode is null ? null : Reason(row.LastErrorCode, view),
            row.NextNeededAt)
        {
            HasCredentials = view.HasCredentials,
            HasOtpSecret = view.HasTotp,
            Holder = Person(row.HolderUserId, view.HolderName),
            Delegate = Person(view.DelegateUserId, view.DelegateName),
            SpidProvider = view.SpidProvider,
            CodeEmail = view.CodeEmail,
            CodePhone = view.CodePhone,
            CodeExpiresAt = view.CodeExpiresAt,
            AssistedExpiresAt = view.AssistedExpiresAt,
            Operations = [.. (card?.Operations ?? []).Select(operation => Operation(operation, row.AllowedOperations.Contains(operation.Key, StringComparer.Ordinal)))],
            Report = view.Report is null ? null : Report(view, view.Report),
        };
    }

    public AgentPortalAccessDto Access(PortalAccessEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var log = entry.Log;
        return new AgentPortalAccessDto(
            log.Id, AgentDtoMapper.NameOf(log.Kind), AgentDtoMapper.NameOf(log.Outcome), log.ReasonCode,
            texts.Reason(log.ReasonCode, log.Outcome == PortalAccessOutcome.Ok ? AgentStepOutcome.Ok : AgentStepOutcome.Failed, null), log.At, log.RunId, Person(log.UserId, entry.UserName));
    }

    public static AgentPortalRequestDto Request(PortalCredentialRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new AgentPortalRequestDto(request.Office, request.To, request.From, request.Houses, request.Subject, request.Body, request.Sent);
    }

    private AgentPortalSiteDto Site(PortalCard card) => new(
        card.Key,
        texts.Pick(card.Name) ?? card.Key,
        texts.Pick(card.Office) ?? string.Empty,
        card.Country,
        card.Regions,
        [.. card.Access.Select(AgentDtoMapper.NameOf)],
        [.. card.Operations.Select(operation => Operation(operation, operation.Kind == PortalOperationKind.Read))],
        card.Status == PortalCardStatus.Verified,
        catalog.IsUsable(card),
        card.OfficeEmail is not null);

    private AgentPortalOperationDto Operation(PortalOperation operation, bool allowed) => new(
        operation.Key, texts.Pick(operation.Name) ?? operation.Key, AgentDtoMapper.NameOf(operation.Kind), AgentDtoMapper.NameOf(operation.Period), operation.DueDay, [.. operation.Inputs.Keys], allowed);

    private AgentPortalReportDto Report(PortalConnectionView view, PortalCheckReport report)
    {
        // A house deleted since the check has no name any more.
        IReadOnlyList<AgentPortalHouseDto> Houses(IReadOnlyList<Guid> ids) =>
            [.. ids.Where(view.PropertyNames.ContainsKey).Select(id => new AgentPortalHouseDto(id, view.PropertyNames[id]))];

        return new AgentPortalReportDto(
            report.At, Houses(report.Found), Houses(report.Missing), report.Unknown,
            [.. report.Operations.Select(check => new AgentPortalCheckDto(
                check.Operation, texts.Pick(view.Card?.Operation(check.Operation)?.Name) ?? check.Operation, check.Period, check.Ok, check.Ok || check.ReasonCode is null ? null : Reason(check.ReasonCode, view)))]);
    }

    private string Reason(string code, PortalConnectionView view) =>
        texts.Reason(code, AgentStepOutcome.Failed, new Dictionary<string, string>(StringComparer.Ordinal) { ["portal"] = texts.Pick(view.Card?.Name) ?? view.Connection.Label });

    private string Text(string key) => PortalTexts.Get(key);

    private static AgentPersonDto? Person(string? id, string? name) => id is null || name is null ? null : new AgentPersonDto(id, name);
}
