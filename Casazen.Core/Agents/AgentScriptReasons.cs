namespace Casazen.Core.Agents;

public static class AgentScriptReasons
{
    public const string Ok = "script.ok";
    public const string NothingToDo = "script.nothing_to_do";

    public const string Timeout = "script.timeout";
    public const string Memory = "script.memory";
    public const string TooManyStatements = "script.too_many_statements";
    public const string Recursion = "script.recursion";
    public const string Syntax = "script.syntax";
    public const string Error = "script.error";
    public const string OutputInvalid = "script.output_invalid";
    public const string OutputTooLarge = "script.output_too_large";
    public const string CallInputInvalid = "script.call_input_invalid";
    public const string FunctionNotDeclared = "script.function_not_declared";
    public const string ToolRejected = "script.tool_rejected";
    public const string ToolFailed = "script.tool_failed";

    public const string AnalysisFailed = "script.analysis_failed";
    public const string CodeTooLarge = "script.code_too_large";
    public const string InputTooLarge = "script.input_too_large";
    public const string FunctionsInvalid = "script.functions_invalid";
    public const string TooManyCalls = "script.too_many_calls";
    public const string ToolTimeout = "script.tool_timeout";
    public const string ToolResultTooLarge = "script.tool_result_too_large";
    public const string NeedsConfirmation = "script.needs_confirmation";
    public const string Busy = "script.busy";
    public const string IsolationUnavailable = "script.isolation_unavailable";
    public const string ProtocolViolation = "script.protocol_violation";
    public const string Terminated = "script.terminated";
    public const string Off = "script.off";
    public const string Missing = "script.missing";
    public const string Altered = "script.altered";

    // The isolated process is untrusted once a script runs in it: it may only end with one of these.
    public static IReadOnlySet<string> ReportedByScriptProcess { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Timeout, Memory, TooManyStatements, Recursion, Syntax, Error, OutputInvalid, OutputTooLarge, CallInputInvalid,
        FunctionNotDeclared, ToolRejected, ToolFailed,
    };
}
