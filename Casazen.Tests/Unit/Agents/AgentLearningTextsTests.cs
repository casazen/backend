using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public partial class AgentLearningTextsTests
{
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    private static readonly string[] Days = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    private static readonly string[] Moments =
    [
        "arrival-0d", "arrival-1d", "arrival-2d", "arrival-3d", "arrival-week", "arrival-early", "stay", "departure-0d", "departure+1d", "departure+2d", "departure+3d",
        "departure+week", "departure+later", "night-0d", "night-1d", "night-2d", "night-3d", "night-week", "night-early",
    ];

    private static Dictionary<string, string> Texts(CultureInfo culture) => AgentLearningTexts.Resources.GetResourceSet(culture, true, false)!
        .Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    [Fact]
    public void Resources_HaveTheSameKeysAndTheSameFacts_InBothLanguages()
    {
        var (italian, english) = (Texts(CultureInfo.InvariantCulture), Texts(CultureInfo.GetCultureInfo("en")));

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(italian, text => Assert.Equal(Facts(text.Value), Facts(english[text.Key])));
        Assert.All(italian.Concat(english), text => Assert.False(string.IsNullOrWhiteSpace(text.Value), text.Key));
    }

    [Fact]
    public void Suggestion_EveryActionInEverySituation_HasAllItsTexts()
    {
        AutomationSuggestionNames[] names = [new(), new("Casa Trastevere (TEST)"), new(null, "Marco (TEST)"), new("Casa Trastevere (TEST)", "Marco (TEST)")];
        foreach (var kind in OperatorActionCatalog.All)
        {
            string[] situation = kind.Code switch
            {
                OperatorActionCodes.ListExport => ["list.guestRegister"],
                OperatorActionCodes.MessageSend or OperatorActionCodes.DraftApprove or OperatorActionCodes.ReceiptUpload or OperatorActionCodes.PriceChange or OperatorActionCodes.CalendarBlock => [],
                _ => ["category.linen"],
            };
            foreach (var extra in new[] { null, OperatorActionConditions.LateArrival, OperatorActionConditions.WeekendNights })
            {
                string[] conditions = extra is null ? situation : [.. situation, extra];
                foreach (var name in names)
                {
                    foreach (var moment in Moments)
                        AssertWhole(new AutomationPattern(kind.Code, "booking", moment, conditions, null, null, null, 6, 30, 1m), name);
                    foreach (var day in Days)
                        AssertWhole(new AutomationPattern(kind.Code, "booking", null, conditions, null, day, null, 4, 28, 1m), name);
                }
            }
        }

        static void AssertWhole(AutomationPattern pattern, AutomationSuggestionNames name)
        {
            foreach (var culture in new[] { Italian, English })
            {
                foreach (var text in new Func<AutomationPattern, AutomationSuggestionNames, CultureInfo, string>[] { AgentLearningTexts.Title, AgentLearningTexts.Detail, AgentLearningTexts.When, AgentLearningTexts.What, AgentLearningTexts.Request })
                {
                    var sentence = text(pattern, name, culture);
                    Assert.False(string.IsNullOrWhiteSpace(sentence));
                    Assert.DoesNotContain("{", sentence, StringComparison.Ordinal);
                    Assert.DoesNotContain("  ", sentence, StringComparison.Ordinal);
                }
            }
        }
    }

    [Fact]
    public void Suggestion_ForLateArrivals_SaysWhatTheMockupSays()
    {
        var pattern = new AutomationPattern(OperatorActionCodes.MessageSend, "booking", "arrival-1d", [OperatorActionConditions.LateArrival], OperatorActionConditions.ChoiceByHand, null, null, 6, 30, 1m);
        var names = new AutomationSuggestionNames();

        Assert.Equal("Scrivi spesso a chi arriva tardi", AgentLearningTexts.Title(pattern, names, Italian));
        Assert.Equal("Negli ultimi 30 giorni hai mandato 6 volte le istruzioni per l'arrivo dopo le 21.", AgentLearningTexts.Detail(pattern, names, Italian));
        Assert.Equal("Un ospite arriva dopo le 21", AgentLearningTexts.When(pattern, names, Italian));
        Assert.Equal("Mando le istruzioni il giorno prima", AgentLearningTexts.What(pattern, names, Italian));
        Assert.Equal("Quando un ospite arriva dopo le 21, manda le istruzioni il giorno prima.", AgentLearningTexts.Request(pattern, names, Italian));
    }

    [Fact]
    public void Suggestion_OfAWeeklyJobAndOfASupplier_NameTheDay()
    {
        var linen = new AutomationPattern(OperatorActionCodes.ServiceRequest, "serviceRequest", null, ["category.linen"], null, "fri", null, 4, 28, 1m);
        Assert.Equal("Ogni venerdì chiedi un servizio: biancheria", AgentLearningTexts.Title(linen, new(), Italian));
        Assert.Equal("Lo hai fatto 4 venerdì di fila.", AgentLearningTexts.Detail(linen, new(), Italian));

        var marco = new AutomationPattern(OperatorActionCodes.SupplierChoose, "serviceRequest", null, ["category.cleaning", "day.sun"], "choice.supplier.x", "sun", null, 4, 28, 1m);
        Assert.Equal("Scegli sempre Marco (TEST) per la domenica", AgentLearningTexts.Title(marco, new(null, "Marco (TEST)"), Italian));
        Assert.Equal("Hai scelto Marco (TEST) per 4 domeniche di fila.", AgentLearningTexts.Detail(marco, new(null, "Marco (TEST)"), Italian));
        Assert.Equal("You chose Marco (TEST) for 4 Sundays in a row.", AgentLearningTexts.Detail(marco, new(null, "Marco (TEST)"), English));
    }

    [Fact]
    public void Memory_OfAHabit_IsReadInTheLanguageOfTheReader()
    {
        var dayOff = AgentMemoryValue.Noticed(AgentMemoryCodes.SupplierDayOff, new Dictionary<string, string> { ["day"] = "mon", ["cases"] = "4", ["total"] = "4" });
        Assert.Equal("Anna non lavora il lunedì", AgentLearningTexts.Memory(dayOff, "Anna", Italian));
        Assert.Equal("Anna does not work on Mondays", AgentLearningTexts.Memory(dayOff, "Anna", English));
        Assert.Equal("Ha rifiutato 4 lunedì su 4", AgentLearningTexts.Source(dayOff, Italian));

        var checkOut = AgentMemoryValue.Noticed(AgentMemoryCodes.CheckOutTime, new Dictionary<string, string> { ["time"] = "11:00", ["cases"] = "3" });
        Assert.Equal("A Casa Trastevere (TEST) il check-out è alle 11:00", AgentLearningTexts.Memory(checkOut, "Casa Trastevere (TEST)", Italian));
        Assert.Null(AgentLearningTexts.Memory(checkOut, null, Italian));

        var written = AgentMemoryValue.Of("Biancheria doppia per ogni soggiorno");
        Assert.Equal("Biancheria doppia per ogni soggiorno", AgentLearningTexts.Memory(written, null, English));
        Assert.Null(AgentLearningTexts.Source(written, Italian));
    }

    [Fact]
    public void Memory_OfWhatTheGuestsAsk_HasWordsForEveryTopicAndContext()
    {
        var late = GuestRequest(GuestRequestTopics.SelfCheckIn, GuestStayContext.AfterNine);
        Assert.Equal("6 ospiti su 10 che arrivano dopo le 21 chiedono il self check-in", AgentLearningTexts.Memory(late, null, Italian));
        Assert.Equal("32 richieste in 12 mesi", AgentLearningTexts.Source(late, Italian));
        Assert.Equal("6 ospiti su 10 chiedono dove parcheggiare", AgentLearningTexts.Memory(GuestRequest(GuestRequestTopics.Parking, GuestStayContext.Anyone), null, Italian));

        string[] languages = ["it", "en", "de", "fr", "es", "pt"];
        var contexts = languages.SelectMany(language => Enumerable.Range(1, 12).SelectMany(month => new[] { (1, 0), (2, 0), (3, 0), (2, 1) }.SelectMany(group => new[] { "22:00", "15:00" }.SelectMany(
            hour => GuestStayContext.Of(hour, group.Item1, group.Item2, language, new DateTime(2026, month, 1, 0, 0, 0, DateTimeKind.Utc)).Codes)))).Distinct().Where(code => code != GuestStayContext.Anyone);
        foreach (var culture in new[] { Italian, English })
        {
            var plain = AgentLearningTexts.Memory(GuestRequest(GuestRequestTopics.Wifi, GuestStayContext.Anyone), null, culture);
            Assert.All(contexts, context => Assert.NotEqual(plain, AgentLearningTexts.Memory(GuestRequest(GuestRequestTopics.Wifi, context), null, culture)));
            Assert.All(GuestRequestTopics.All, topic => Assert.NotNull(AgentLearningTexts.Memory(GuestRequest(topic, GuestStayContext.Anyone), null, culture)));
        }
    }

    private static AgentMemoryValue GuestRequest(string topic, string context) => AgentMemoryValue.Noticed(
        AgentMemoryCodes.GuestRequest, new Dictionary<string, string> { ["topic"] = topic, ["context"] = context, ["outOfTen"] = "6", ["requests"] = "32", ["months"] = "12" });

    private static IEnumerable<string> Facts(string text) => Fact().Matches(text).Select(match => match.Value).Order(StringComparer.Ordinal);

    [GeneratedRegex(@"\{\w+\}")]
    private static partial Regex Fact();
}
