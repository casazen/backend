using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Routines.Contracts;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentRoutineTextsTests
{
    // Answers of the pages of the routines to a wrong request: no execution ends with one of them.
    private static readonly string[] NeverAnOutcome =
    [
        RoutineCodes.NameInvalid, RoutineCodes.EventTypeInvalid, RoutineCodes.EventNotAvailable, RoutineCodes.EventConfigInvalid, RoutineCodes.ActionConfigInvalid, RoutineCodes.LimitReached,
        RoutineCodes.SimulationPayloadInvalid, RoutineCodes.NeedsOrgScope, RoutineCodes.NeedsPaymentPermission,
        HostAutomationCodes.Invalid, HostAutomationCodes.NotActive, HostAutomationCodes.UnknownTarget, HostAutomationCodes.NeedsAi,

        // The documents of the owners are no step of a flow.
        HostAutomationCodes.OwnerNoAccess, HostAutomationCodes.DocumentRenewed,
    ];

    private static readonly IServiceProvider Services = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider();
    private static readonly IStringLocalizer<SharedResources> Shared = Services.GetRequiredService<IStringLocalizer<SharedResources>>();
    private static readonly IStringLocalizer<AgentRoutineResources> Own = Services.GetRequiredService<IStringLocalizer<AgentRoutineResources>>();
    private static readonly ResourceManager Resources = new(typeof(AgentRoutineResources));
    private static readonly AgentTexts Texts = new(Shared, [new AgentTextSource(Resources)]);

    public static TheoryData<string> Codes => new(
        ConstantsOf(typeof(AgentRoutineReasons))
            .Concat(ConstantsOf(typeof(RoutineCodes)).Except(NeverAnOutcome).Select(AgentRoutineReasons.OfRoutine))
            .Concat(ConstantsOf(typeof(HostAutomationCodes)).Except(NeverAnOutcome).Select(AgentRoutineReasons.OfBuiltin))
            .Distinct());

    [Theory]
    [MemberData(nameof(Codes))]
    public void EveryReason_HasItsWordsInBothLanguages(string code)
    {
        Assert.False(Own[$"AgentReason{AgentTextKeys.Pascal(code)}"].ResourceNotFound, code);
        Assert.NotEqual(Reason("it", code), Reason("en", code));
        Assert.DoesNotContain("{", Reason("it", code), StringComparison.Ordinal);
    }

    [Fact]
    public void Resources_HaveTheSameKeysInBothLanguages()
    {
        var (italian, english) = (KeysOf(CultureInfo.InvariantCulture), KeysOf(CultureInfo.GetCultureInfo("en")));

        Assert.NotEmpty(italian);
        Assert.Equal(italian, english);
        Assert.DoesNotContain(italian, key => !Shared[key].ResourceNotFound);
    }

    [Fact]
    public void EveryRoutineAction_HasAName()
    {
        Assert.All(Enum.GetNames<RoutineActionType>(), type => Assert.False(Own[$"AgentToolRoutine{type}"].ResourceNotFound, type));
    }

    [Fact]
    public void EveryJobOfCasaZen_SaysWhatItDoesAndWhen()
    {
        var builtins = new AgentBuiltinTexts(Own);

        Assert.Equal("Ricevute di Alloggiati Web", In("it", () => builtins.Name(AgentBuiltinKeys.AlloggiatiReceipts)));
        Assert.All(AgentBuiltinKeys.All, key =>
        {
            Assert.DoesNotContain("AgentBuiltin", builtins.Name(key) + builtins.Goal(key), StringComparison.Ordinal);
            Assert.False(Own[$"AgentBuiltin{AgentTextKeys.Pascal(key)}Start"].ResourceNotFound, key);
        });
    }

    [Fact]
    public void Reason_ManyActions_SaysHowMany()
    {
        var text = In("it", () => Texts.Reason(AgentRoutineReasons.WouldDoMore, AgentStepOutcome.Ok, new Dictionary<string, string> { ["count"] = "3" }));

        Assert.Equal("La routine farebbe 3 azioni", text);
    }

    private static string Reason(string language, string code) => In(language, () => Texts.Reason(code, AgentStepOutcome.Ok, null));

    private static IEnumerable<string> ConstantsOf(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string)).Select(field => (string)field.GetRawConstantValue()!);

    private static List<string> KeysOf(CultureInfo culture) =>
        [.. Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).Order(StringComparer.Ordinal)];

    private static T In<T>(string language, Func<T> read)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            return read();
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
