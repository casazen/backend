namespace Casazen.Core.Agents.Contracts;

/// <summary>The codes of the steps that run a routine or a job CasaZen already does by itself.</summary>
public static class AgentRoutineReasons
{
    public const string Done = "routine.done";
    public const string NothingToDo = "routine.nothing_to_do";
    public const string ConditionNotMet = "routine.condition_not_met";
    public const string TestMode = "routine.test_mode";
    public const string Waiting = "routine.waiting";
    public const string Running = "routine.running";
    public const string Stuck = "routine.stuck";
    public const string Missing = "routine.missing";
    public const string Off = "routine.off";
    public const string OwnerNoPermission = "routine.owner_no_permission";
    public const string WouldDo = "routine.would";
    public const string WouldDoMore = "routine.would_more";

    public const string BuiltinDone = "builtin.done";
    public const string BuiltinSimulated = "builtin.simulated";
    public const string BuiltinOff = "builtin.off";
    public const string BuiltinNotForCase = "builtin.not_for_case";
    public const string BuiltinOwnerNoPermission = "builtin.owner_no_permission";
    public const string BuiltinFailed = "builtin.failed";

    // The engine of the routines and the automations have codes of their own: here they keep their name, under one family.
    public static string OfRoutine(string code) => "routine." + Bare(code, "routine_");

    public static string OfBuiltin(string code) => "builtin." + Bare(code, "cleaning_");

    private static string Bare(string code, string prefix) => code.StartsWith(prefix, StringComparison.Ordinal) ? code[prefix.Length..] : code;
}
