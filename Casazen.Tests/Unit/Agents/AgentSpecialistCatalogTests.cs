using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public partial class AgentSpecialistCatalogTests
{
    public static TheoryData<string> Keys() => [.. AgentSpecialistCatalog.All.Select(specialist => specialist.Key)];

    [Theory]
    [MemberData(nameof(Keys))]
    public void Specialist_UsesOnlyToolsAndSkillsThatExist(string key)
    {
        var specialist = AgentSpecialistCatalog.Find(key)!;

        Assert.Empty(specialist.Tools.Except(AgentParts.Tools.Select(tool => tool.Name), StringComparer.Ordinal));
        Assert.Empty(specialist.Skills.Except(AgentParts.Skills.Select(skill => skill.Name), StringComparer.Ordinal));
        Assert.InRange(specialist.Tools.Count, specialist.UsesAi ? 1 : 0, AgentFlowDefinitionValidator.MaxToolsPerAgent);
        Assert.Equal(specialist.UsesAi, specialist.Skills.Count > 0);
        Assert.Equal(specialist.Tools.Count, specialist.Tools.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void Specialist_HasItsWordsInBothLanguages(string key)
    {
        var card = new AgentSpecialists().Find(key)!;

        foreach (var text in new[] { card.Name, card.Mission, card.NeverAlone })
        {
            Assert.False(string.IsNullOrWhiteSpace(text.It));
            Assert.False(string.IsNullOrWhiteSpace(text.En));
            Assert.NotEqual(text.It, text.En);
        }
    }

    // The one who checks a job never does it: not because it is told so, but because it has no tool for it. Who answers the guests never offers them dates or a price.
    [Fact]
    public void Specialists_WriteOnlyWhatIsTheirs()
    {
        string[] writes = [.. AgentParts.Tools.Where(tool => tool.Effect != AgentToolEffect.Read).Select(tool => tool.Name)];

        Assert.Equal(["cleaning.ask_proof"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Quality)!.Tools.Intersect(writes));
        Assert.Equal(["guests.send_house_notice", "guests.reply", "guide.save_section"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Guests)!.Tools.Intersect(writes));
        Assert.Equal(["bookings.create", "stays.offer_change", "stays.say_not_possible"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Bookings)!.Tools.Intersect(writes));
        Assert.Equal(["pricing.apply"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Prices)!.Tools.Intersect(writes));
        Assert.Equal(["calendar.apply_rules", "pricing.set_stay_discounts"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Revenue)!.Tools.Intersect(writes));
        Assert.Equal(
            ["properties.create", "properties.update", "properties.set_cin", "properties.publish"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Properties)!.Tools.Intersect(writes));
        Assert.Equal(["supplier.payment.prepare"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Accounting)!.Tools.Intersect(writes));
        Assert.Empty(AgentSpecialistCatalog.Find(AgentSpecialistKeys.Compliance)!.Tools.Intersect(writes));
        Assert.Equal(["marketing.prepare_campaign"], AgentSpecialistCatalog.Find(AgentSpecialistKeys.Marketing)!.Tools.Intersect(writes));
    }

    // An instruction that names a tool that is not there makes the AI invent a call: every name in the text is a tool of the catalog or a code the tools answer with.
    [Fact]
    public void Instructions_NameOnlyWhatExists()
    {
        var known = AgentParts.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var skill in AgentParts.Skills)
        {
            Assert.InRange(skill.Instructions.Length, 100, 4_000);
            var unknown = Name().Matches(skill.Instructions).Select(match => match.Value)
                .Where(name => !known.Contains(name) && AgentParts.Text($"AgentReason{AgentTextKeys.Pascal(name)}", "it") is null)
                .Distinct(StringComparer.Ordinal);
            Assert.True(!unknown.Any(), $"{skill.Name}: {string.Join(", ", unknown)}");
        }
    }

    [Fact]
    public void Skills_AreUsedAndHaveAName()
    {
        var used = AgentSpecialistCatalog.All.SelectMany(specialist => specialist.Skills).ToHashSet(StringComparer.Ordinal);

        Assert.All(AgentParts.Skills, skill =>
        {
            Assert.Contains(skill.Name, used);
            Assert.False(string.IsNullOrWhiteSpace(AgentParts.Text($"AgentSkill{AgentTextKeys.Pascal(skill.Name)}", "it")));
        });
    }

    [GeneratedRegex(@"\b(?:activities|bookings?|calendar|cleaning|guests|guide|marketing|owners|pricing|properties|stays|supplier)\.[a-z]+(?:_[a-z]+)*\b")]
    private static partial Regex Name();
}
