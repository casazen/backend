namespace Casazen.ScriptHost;

internal sealed record ScriptJob(
    string Code, IReadOnlyList<string> Functions, string InputJson, string TimeZone, DateTimeOffset Now, ulong Seed,
    int TimeoutMs, int MemoryMb, int MaxStatements, int MaxOutputBytes, int MaxCallInputBytes);

internal sealed record ToolReply(ToolReplyKind Kind, string Payload);

internal enum ToolReplyKind { Value, Rejected, Failed }

internal sealed record ScriptOutcome(string ReasonCode, string? OutputJson = null, int? Line = null, int? Column = null);
