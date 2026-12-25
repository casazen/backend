using System.Text.Json;
using System.Text.Json.Serialization;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>Writes what a model would answer, in the shapes the Builder asks for. A member that is null is left out, as a model does.</summary>
internal static class Simulated
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Of a flow that starts at fixed times: there is no booking to start from, so it looks for the next ones.</summary>
    public const string CountBeds = """
        const prossimi = casazen.bookings.arrivals({ days: 7 });
        if (prossimi.arrivals.length === 0) return { nothingToDo: true };
        return { arrivi: prossimi.arrivals.length, letti: prossimi.arrivals.map(arrivo => arrivo.bedsToPrepare) };
        """;

    /// <summary>Asks the supplier called supplier_1 for the cleaning after the stay of the case.</summary>
    public const string AskFirstSupplier = """return casazen.supplier.request({ bookingId: input.case.bookingId, supplierId: "supplier_1" });""";

    public static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, Options);

    public static JsonElement Understood(
        string intent, string wish, string reply = "Va bene.", (string Kind, string Text)[]? names = null, string[]? flows = null, string[]? starts = null, string[]? functions = null,
        object? page = null, string? memory = null, object? question = null, object? lacking = null, string? ready = null, bool? exact = null, bool? routine = null, bool? once = null) =>
        Json(new { intent, wish, reply, names = names?.Select(name => new { name.Kind, name.Text }), flows, starts, functions, once, routine, ready, exact, page, memory, question, lacking });

    public static object Page(string key, params (string Name, string Value)[] filters) => new { key, filters = filters.Select(filter => new { filter.Name, filter.Value }) };

    public static object Ask(string text, string kind = "text", params string[] options) => new { text, kind, options = options.Length == 0 ? null : options.Select(label => new { label }) };

    public static object Lack(string why, string? nearest = null, string? title = null, string? function = null) => new { title, why, nearest, function };

    public static JsonElement Flow(
        string name, string words, object[] steps, object[]? starts = null, string[]? checks = null, string relation = "none", string? flow = null, string? before = null, string? after = null,
        string[]? houses = null, decimal? maxAmount = null, string[]? ask = null, object? deadline = null, object? question = null, string? ready = null) =>
        Json(new { relation, flow, before, after, question, ready, name, goal = words, words, houses, maxAmount, starts, checks, ask, deadline, steps });

    public static JsonElement Covered(string flow, string before) => Json(new { relation = "covers", flow, before });

    public static JsonElement Cannot(string why, string? nearest = null, string? function = null) => Json(new { relation = "none", cannot = Lack(why, nearest, function: function) });

    public static object On(string name, int? offsetHours = null) => new { kind = "event", @event = name, offsetHours };

    public static object At(string time, params int[] days) => new { kind = "schedule", time, days };

    public static object OnRequest() => new { kind = "request" };

    public static object Calls(params string[] fields) => new { kind = "webhook", fields };

    public static object Keep(string key, string[]? after = null, string? message = null) => new { key, keep = true, after, message };

    public static object Agent(string key, string title, string why, string[] tools, string[]? after = null, string? when = null, string? message = null) =>
        new { key, kind = "agent", title, agentName = "Aiuto", why, tools, after, when, message };

    public static object Confirm(string key, string message, string[]? after = null, string? when = null) => new { key, kind = "confirm", title = "Chiede a te", message, after, when };

    public static object Check(string key, string check, string[]? after = null) => new { key, kind = "check", title = "Controlla", checks = new[] { check }, after };

    public static object Script(string key, string explanation, string code, string[] tools, string[]? after = null) =>
        new { key, kind = "script", title = "Prepara", explanation, code, tools, after };

    public static object Webhook(string key, string target, string[]? after = null, bool spends = true, string? when = null, string[]? input = null) =>
        new { key, kind = "webhook", title = "Manda", target, after, spends, when, input };

    public static object Site(string key, string target, string[]? after = null) => new { key, kind = "browser", titleIt = "Guarda il sito", titleEn = "Looks at the site", target, after };

    public static object Routine(string key, string name, string start, object[] actions, int? days = null, int? hours = null) =>
        new { key, kind = "routine", title = name, routine = new { name, summary = name, @event = start, days, hours, actions } };

    public static object Message(string body) => new { type = "MessageToGuest", body, language = "it" };

    public static object ToDo(string text) => new { type = "CreateActivity", text };

    /// <summary>One thing is missing while the job is being done.</summary>
    public static JsonElement Asks(string text, string kind = "text") => Json(new { status = "ask", text, question = Ask(text, kind) });

    public static JsonElement Done(string text) => Json(new { status = "done", text });

    /// <summary>What the person wants now is not the job that was going on.</summary>
    public static JsonElement SomethingElse() => Json(new { status = "other" });

    public static JsonElement Needs(params string[] functions) => Json(new { status = "need", functions });
}

/// <summary>One call of a function by the model, among its answers.</summary>
internal sealed record Call(string Tool, object Input);
