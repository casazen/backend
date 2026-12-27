using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderRecipesTests
{
    private const int CheckInLinkDays = 7;

    private static readonly BuilderAbilities Skilled = BuilderWholeCatalog.Skilled;
    private static readonly BuilderShortlist Near = new(Skilled);
    private static readonly AgentScriptAnalyzer Analyzer = new(Options.Create(new AgentScriptOptions()));

    public static TheoryData<string, string> Everyone
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var key in BuilderRecipes.Keys)
            {
                data.Add(key, "it");
                data.Add(key, "en");
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Everyone))]
    public void Recipe_AsItIs_PassesWhatAPlanOfTheModelPasses(string key, string language)
    {
        var abilities = BuilderCatalog.WithRecipes(BuilderWholeCatalog.Abilities, language);
        var recipe = abilities.Ready.Single(flow => flow.Key == key);
        var context = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(recipe.Name), abilities);

        var plan = BuilderReadyPlan.Of(context, new Understanding { Intent = Understanding.Automation, Wish = recipe.Name, Ready = key, Exact = true }, null);
        var draft = BuilderPlanReader.Read(plan!, context, null, null, Analyzer, CheckInLinkDays);

        Assert.Empty(draft.Problems);
        Assert.Equal(recipe.Definition.Steps.Select(step => (step.Key, step.Kind)), draft.Proposal!.Definition.Steps.Select(step => (step.Key, step.Kind)));
        Assert.Equal((recipe.Scripts.Count, recipe.Routines.Count), (draft.Proposal.Scripts.Count, draft.Proposal.Routines.Count));
        Assert.All(recipe.Scripts, script => Assert.Empty(Analyzer.Analyze(script.Code, script.AllowedFunctions).Problems));
    }

    private static PlanAnswer? Planned(BuilderReadyFlow recipe, string words, Func<BuilderAbilities, BuilderAbilities> with)
    {
        var context = BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(words), with(Skilled));
        return BuilderReadyPlan.Of(context, new Understanding { Intent = Understanding.Automation, Wish = recipe.Name, Ready = recipe.Key, Exact = true }, null);
    }

    private static BuilderAbilities Corrected(BuilderAbilities abilities, BuilderReadyFlow recipe, params string[] codes) =>
        abilities with { Learned = [new BuilderLearned(BuilderFlowText.FunctionsOf(recipe.Definition), codes, [])] };

    [Fact]
    public void Recipe_WhoseHourTheyMoved_StartsAtTheirHourUnlessTheySayOne()
    {
        var recipe = Skilled.Ready.Single(flow => flow.Key == "weekly-supplier-payments");

        var plan = Planned(recipe, recipe.Name, abilities => Corrected(abilities, recipe, "time_moved:10:15"));
        Assert.Equal("10:15", Assert.Single(plan!.Starts!).Time);
        Assert.Equal(recipe.Definition.Triggers[0].Days, plan.Starts![0].Days);
        Assert.Null(Planned(recipe, $"{recipe.Name} alle 9", abilities => Corrected(abilities, recipe, "time_moved:10:15"))?.Starts);
    }

    [Fact]
    public void Recipe_TheyWantInAnotherWay_IsLeftToTheModel()
    {
        var recipe = Skilled.Ready.Single(flow => flow.Key == "weekly-supplier-payments");

        Assert.NotNull(Planned(recipe, recipe.Name, abilities => abilities));
        Assert.Null(Planned(recipe, recipe.Name, abilities => Corrected(abilities, recipe, "start_changed")));
        Assert.Null(Planned(recipe, recipe.Name, abilities => abilities with { Ready = [.. abilities.Ready.Select(flow => flow with { IsLowered = flow.Key == recipe.Key })] }));
    }

    [Fact]
    public void Ready_WhatWorkedManyTimes_ComesBeforeTheOthersAndWhatTheyRefusedAfter()
    {
        var recipe = Skilled.Ready.Single(flow => flow.Key == "weekly-supplier-payments");
        BuilderReadyFlow Yours(string key, string asked, bool works) => recipe with { Key = key, Origin = BuilderReadyOrigin.Experience, Asked = asked, Works = works };
        IReadOnlyList<BuilderReadyFlow> Found(bool works) =>
            new BuilderShortlist(Skilled with { Ready = [Yours("yours_1", recipe.Name, false), Yours("yours_2", "fornitori", works), .. Skilled.Ready] }).Ready(recipe.Name);

        Assert.Equal("yours_2", Found(works: true)[0].Key);

        var first = Near.Ready(recipe.Name)[0];
        var lowered = new BuilderShortlist(Skilled with { Ready = [.. Skilled.Ready.Select(flow => flow with { IsLowered = flow.Key == first.Key })] }).Ready(recipe.Name);
        Assert.NotEqual(first.Key, lowered[0].Key);
    }

    [Fact]
    public void Recipes_AreAllThereAndNeedNoAgent()
    {
        var recipes = Skilled.Ready.Where(flow => flow.Origin == BuilderReadyOrigin.Recipe).ToList();

        Assert.Equal(BuilderRecipes.Keys.Order(), recipes.Select(recipe => recipe.Key).Order());
        Assert.InRange(recipes.Count, 15, 30);
        Assert.DoesNotContain(recipes, recipe => recipe.Definition.UsesAi());
        Assert.Empty(BuilderRecipes.Keys.Intersect(BuilderWholeCatalog.Abilities.Ready.Select(flow => flow.Key)));
    }

    [Fact]
    public void Texts_AreInBothLanguagesWithTheSameVariables()
    {
        var italian = BuilderRecipeTexts.Resources.GetResourceSet(System.Globalization.CultureInfo.InvariantCulture, true, false)!.Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);
        var english = BuilderRecipeTexts.Resources.GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo("en"), true, false)!.Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);

        Assert.Equal(italian.Keys.Order(), english.Keys.Order());
        Assert.All(italian, text => Assert.Equal(Variables(text.Value), Variables(english[text.Key])));
        static IEnumerable<string> Variables(string text) => Regex.Matches(text, @"\{\{\w+\}\}").Select(match => match.Value).Order();
    }

    /// <summary>A recipe that would end in a no is not offered, whatever is missing.</summary>
    [Theory]
    [InlineData("supplier.remind", "silent-suppliers")]
    [InlineData("pricing.apply", "empty-nights-discount")]
    [InlineData("stays.offer_change", "free-night-offer")]
    [InlineData("calendar.apply_rules", "fill-gaps")]
    [InlineData("marketing.prepare_campaign", "quiet-weeks-campaign")]
    [InlineData("revenue.strategy", "event-invitation")]
    public void Recipe_WithoutOneOfItsFunctions_IsNotThere(string function, string recipe)
    {
        var abilities = BuilderCatalog.WithRecipes(BuilderWholeCatalog.Abilities with { Tools = [.. BuilderWholeCatalog.Tools.Where(tool => tool.Name != function)] }, "it");

        Assert.DoesNotContain(abilities.Ready, flow => flow.Key == recipe);
        Assert.Contains(abilities.Ready, flow => flow.Key == "arrival-directions");
    }

    /// <summary>With the revenue strategy the numbers are the ones of the organization, and the words say it; without it the flow stays as it was.</summary>
    [Theory]
    [InlineData("empty-nights-discount")]
    [InlineData("full-house-raise")]
    public void Recipe_OfPrices_KeepsToTheStrategyOnlyWhereThereIsOne(string key)
    {
        var without = BuilderCatalog.WithRecipes(BuilderWholeCatalog.Abilities with { Tools = [.. BuilderWholeCatalog.Tools.Where(tool => tool.Name != "revenue.strategy")] }, "it").Ready.Single(flow => flow.Key == key);
        var with = Skilled.Ready.Single(flow => flow.Key == key);

        Assert.DoesNotContain("revenue.strategy", BuilderFlowText.FunctionsOf(without.Definition));
        Assert.DoesNotContain("strategia", without.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("revenue.strategy", BuilderFlowText.FunctionsOf(with.Definition));
        Assert.Contains("strategia", with.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Recipes_OfRoutines_NeedTheRoutines()
    {
        var abilities = BuilderCatalog.WithRecipes(BuilderWholeCatalog.Abilities with { Routine = null }, "it");

        Assert.DoesNotContain(abilities.Ready, flow => flow.Routines.Count > 0);
        Assert.Contains(abilities.Ready, flow => flow.Key == "silent-suppliers");
    }

    [Fact]
    public void Recipes_ArePlacedOnlyWithTheSkill() => Assert.All(BuilderWholeCatalog.Abilities.Ready, flow => Assert.True(flow.IsForPeople));

    [Theory]
    [InlineData("Il giorno prima dell'arrivo manda all'ospite l'indirizzo e come entrare", "arrival-directions")]
    [InlineData("Send the guest the address and how to get in the day before they arrive", "arrival-directions")]
    [InlineData("Se chi pulisce non si fa vivo, la sera dagli una svegliata", "silent-suppliers")]
    [InlineData("Due giorni prima ricorda all'ospite di fare il check-in online", "check-in-reminder")]
    [InlineData("Remind guests to complete the online check-in before they come", "check-in-reminder")]
    [InlineData("La sera prima della partenza ricorda agli ospiti a che ora devono uscire", "departure-reminder")]
    [InlineData("Remind the guest of the check-out time the day before", "departure-reminder")]
    [InlineData("Dopo la partenza chiedi una recensione all'ospite", "review-invitation")]
    [InlineData("Ask for a review the day after they leave", "review-invitation")]
    [InlineData("Il giorno dopo l'arrivo chiedi all'ospite se è tutto a posto", "stay-check")]
    [InlineData("Ask the guest if everything is fine after the first night", "stay-check")]
    [InlineData("Avvisami se una pulizia è in ritardo", "late-cleaning-alert")]
    [InlineData("Tell the team when a cleaning is overdue", "late-cleaning-alert")]
    [InlineData("Se un fornitore non risponde sollecitalo la sera", "silent-suppliers")]
    [InlineData("Chase the suppliers who have not replied", "silent-suppliers")]
    [InlineData("Ogni venerdì prepara i pagamenti dei fornitori per i lavori conclusi", "weekly-supplier-payments")]
    [InlineData("Every Friday prepare the payments of the finished jobs", "weekly-supplier-payments")]
    [InlineData("Il lunedì abbassa il prezzo delle notti rimaste vuote", "empty-nights-discount")]
    [InlineData("Give a last minute discount on the empty nights", "empty-nights-discount")]
    [InlineData("Ogni settimana controlla i buchi tra le prenotazioni e adatta il minimo", "fill-gaps")]
    [InlineData("Every Monday fix the gaps nobody can book", "fill-gaps")]
    [InlineData("Quando la casa è quasi tutta prenotata aumenta il prezzo delle notti rimaste", "full-house-raise")]
    [InlineData("Raise the prices when occupancy is high", "full-house-raise")]
    [InlineData("Se il mese prossimo è mezzo vuoto prepara una mail per chi è già venuto", "quiet-weeks-campaign")]
    [InlineData("When occupancy is low email past guests", "quiet-weeks-campaign")]
    [InlineData("Prima di ogni evento segnato manda un invito agli ospiti", "event-invitation")]
    [InlineData("Invite past guests before every big event", "event-invitation")]
    [InlineData("Se dopo la partenza la casa resta libera, offri all'ospite una notte in più a 70 euro", "free-night-offer")]
    [InlineData("If nobody arrives after a guest, offer them one more night", "free-night-offer")]
    [InlineData("Quando annullano una prenotazione avvisa la squadra", "cancellation-alert")]
    [InlineData("Tell me when a booking gets cancelled", "cancellation-alert")]
    [InlineData("Ogni lunedì fammi l'elenco di chi arriva in settimana", "week-arrivals")]
    [InlineData("Every Monday show me the list of the arrivals of the week", "week-arrivals")]
    [InlineData("Ogni venerdì dimmi quali lavori hanno finito i fornitori, senza preparare pagamenti", "week-finished-jobs")]
    [InlineData("Every Friday tell me which jobs the suppliers finished", "week-finished-jobs")]
    [InlineData("Quando arriva la ricevuta di Alloggiati mettila nella prenotazione", "file-alloggiati-receipts")]
    [InlineData("File the Alloggiati receipt in the right booking", "file-alloggiati-receipts")]
    [InlineData("Quando un ospite finisce il check-in online crea un'attività per controllare i documenti", "documents-check-task")]
    [InlineData("Add a task to check the documents when the online check-in is completed", "documents-check-task")]
    [InlineData("Avvisami se un pagamento non va a buon fine", "failed-payment-alert")]
    [InlineData("Let the team know when a payment fails", "failed-payment-alert")]
    [InlineData("Informa il proprietario quando arriva una nuova prenotazione", "owner-new-booking")]
    [InlineData("Tell the owner about every new booking", "owner-new-booking")]
    [InlineData("Il giorno prima dell'arrivo ricorda alla squadra di preparare lenzuola e asciugamani", "linen-task")]
    [InlineData("Add a task to prepare the sheets and towels before each arrival", "linen-task")]
    [InlineData("Dopo ogni partenza crea un'attività per controllare se ci sono danni in casa", "house-check-task")]
    [InlineData("After each departure add a task to check the house for damages", "house-check-task")]
    [InlineData("Avvisa la squadra quando un ospite chiede un extra", "extra-request-alert")]
    [InlineData("Alert the team when a guest asks for an extra", "extra-request-alert")]
    [InlineData("Dimmi se chi pulisce chiude il lavoro senza foto", "missing-photos")]
    [InlineData("Tell me when a cleaning is closed with missing photos", "missing-photos")]
    [InlineData("Quando arriva una recensione ricordami di rispondere", "review-answer-task")]
    [InlineData("Remind me to answer every new review", "review-answer-task")]
    public void Recipe_IsFoundByTheWordsOfAPerson(string words, string recipe) => Assert.Contains(recipe, Near.Ready(words).Select(flow => flow.Key));

    [Fact]
    public void Recipe_OfTheAlloggiatiReceipts_LooksEveryMorning_BecauseNothingTellsThatAReceiptArrived()
    {
        var recipe = Near.Ready("Quando arriva la ricevuta di Alloggiati mettila nella prenotazione").First(flow => flow.Key == "file-alloggiati-receipts");

        var start = Assert.Single(recipe.Definition.Triggers);
        Assert.Equal((AgentTriggerKind.Schedule, "09:00"), (start.Kind, start.Time));
    }

    /// <summary>What is about the same words and is another job: the recipe that would be wrong is not the first one the model reads.</summary>
    [Theory]
    [InlineData("Se un ospite chiede di restare una notte in più controlla e fagli la proposta", "free-night-offer")]
    [InlineData("Dopo ogni partenza trova qualcuno che pulisca", "house-check-task")]
    [InlineData("Paga il fornitore quando conferma che ha finito, ma prima controlla", "weekly-supplier-payments")]
    [InlineData("Ogni sera scarica le ricevute di ISTAT e Alloggiati Web, caricale sulla prenotazione corretta e verifica che gli invii siano a posto", "file-alloggiati-receipts")]
    [InlineData("Rispondi alle recensioni che arrivano", "review-invitation")]
    [InlineData("Manda le schedine alla questura quando arriva un ospite", "arrival-directions")]
    public void Recipe_OfAnotherJob_IsNotTheFirst(string words, string recipe) => Assert.NotEqual(recipe, Near.Ready(words).FirstOrDefault()?.Key);

    [Fact]
    public void Recipe_ThatTheModelDidNotName_IsNotDescribedToWriteTheFlow()
    {
        const string Words = "Alza i prezzi a Capodanno";
        Assert.Contains(Near.Ready(Words), flow => flow.Origin == BuilderReadyOrigin.Recipe);

        var focus = BuilderFocus.Of(BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(Words), Skilled), new Understanding { Intent = Understanding.Automation, Wish = Words }, [], null);

        Assert.DoesNotContain(focus.Ready, flow => !flow.IsForPeople);
    }
}
