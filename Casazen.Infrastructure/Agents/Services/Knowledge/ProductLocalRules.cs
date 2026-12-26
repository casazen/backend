using System.Globalization;
using System.Resources;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Regulatory.GuestRegistration;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Knowledge;

/// <summary>
/// The rules of the places where who asks has houses, in the sentences the screens already show: «by when do I report the guests?» has one answer in Italy and another in each canton,
/// so it is not in the guide of everybody.
/// </summary>
public sealed class ProductLocalRules(AppDbContext db, IAgentToolScope scope, IGuestRegistrationRegimeResolver regimes, GuestRuleTexts texts)
{
    public const string GuestRulesPrefix = "rule.guests.";
    public const string GuestRulesTitleKey = "AgentGuideGuestRules";

    public async Task<IReadOnlyList<ProductArticle>> OfAsync(Guid orgId, CancellationToken ct)
    {
        var houses = await db.Properties.AsNoTracking().Where(house => house.OrgId == orgId).ToListAsync(ct);
        var seen = scope.PropertyIds is { } allowed ? [.. houses.Where(house => allowed.Contains(house.Id))] : houses;
        return [.. (await regimes.ResolveManyAsync(seen, ct)).Values
            .Select(resolved => resolved.Regime).OfType<GuestRegistrationRegime>()
            .DistinctBy(regime => regime.Code).OrderBy(regime => regime.Code, StringComparer.Ordinal)
            .Select(regime => ArticleOf(regime, texts.Resources)).OfType<ProductArticle>()];
    }

    internal static ProductArticle? ArticleOf(GuestRegistrationRegime regime, ResourceManager sentences)
    {
        if (Words(AgentConnectionTexts.Resources, GuestRulesTitleKey) is not { } title || Words(sentences, GuestRegistrationRegimeCatalog.SummaryKeyOf(regime.Code)) is not { } summary)
            return null;

        var deadline = regime.DeadlineNoteKey is { } key ? Words(sentences, key) : null;
        return new ProductArticle(
            GuestRulesPrefix + regime.Code, ProductArticleKind.Guide, title, deadline is null ? summary : new AgentFlowText($"{summary.It} {deadline.It}", $"{summary.En} {deadline.En}"));
    }

    private static AgentFlowText? Words(ResourceManager from, string key) =>
        from.GetString(key, CultureInfo.GetCultureInfo("it")) is { } italian && from.GetString(key, CultureInfo.GetCultureInfo("en")) is { } english ? new AgentFlowText(italian, english) : null;
}

/// <summary>The file of the screens that holds the sentences on the registration of the guests: the text stays one.</summary>
public sealed record GuestRuleTexts(ResourceManager Resources);
