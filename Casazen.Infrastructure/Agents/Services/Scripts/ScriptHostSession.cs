using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

// The conversation with one script process. Every limit the process applies to itself is applied again here, where the script cannot reach.
internal sealed partial class ScriptHostSession(
    ScriptHostChannel host,
    AgentScriptRequest request,
    AgentScriptLimits limits,
    IReadOnlyDictionary<string, string> toolsByJavaScriptName,
    AgentScriptOptions options,
    Func<string, JsonElement, CancellationToken, Task<AgentToolResult>> callTool,
    ILogger logger)
{
    private const string Isolation = "linux-seccomp";
    private const string UnnamedToolError = "tool.error";

    // The process stops by itself at the limit and can say why; this margin only covers the way of that answer.
    private static readonly TimeSpan AnswerMargin = TimeSpan.FromMilliseconds(500);

    private readonly Stopwatch _computing = new();
    private readonly Stopwatch _waitingForTools = new();

    public int Calls { get; private set; }

    public int? Line { get; private set; }

    public AgentScriptPosition? StoppedAt { get; private set; }

    private TimeSpan ComputingLeft => TimeSpan.FromMilliseconds(limits.TimeoutMs) + AnswerMargin - _computing.Elapsed;

    public async Task<JsonElement> RunAsync(CancellationToken ct)
    {
        await StartAsync(ct);
        while (true)
        {
            _computing.Start();
            var message = await host.ReceiveAsync(ComputingLeft, ct);
            _computing.Stop();
            switch (Text(message, "type"))
            {
                case "call":
                    await AnswerAsync(message, ct);
                    break;
                case "done":
                    return Output(message);
                default:
                    throw new ScriptEndedException(AgentScriptReasons.ProtocolViolation);
            }
        }
    }

    private async Task StartAsync(CancellationToken ct)
    {
        try
        {
            var allowed = TimeSpan.FromMilliseconds(options.StartupTimeoutMs);
            await host.SendAsync(WriteJob, allowed, ct);
            var answer = await host.ReceiveAsync(allowed, ct);
            if (Text(answer, "type") != "ready" || Text(answer, "isolation") != Isolation)
                throw new ScriptEndedException(AgentScriptReasons.IsolationUnavailable);
        }
        catch (ScriptEndedException)
        {
            throw new ScriptEndedException(AgentScriptReasons.IsolationUnavailable);
        }
    }

    private void WriteJob(Utf8JsonWriter writer)
    {
        writer.WriteString("code", request.Code);
        writer.WriteStartArray("functions");
        foreach (var name in toolsByJavaScriptName.Keys)
            writer.WriteStringValue(name);
        writer.WriteEndArray();
        writer.WritePropertyName("input");
        WriteValue(writer, request.Input);
        writer.WriteString("timeZone", options.TimeZone);
        writer.WriteNumber("now", new DateTimeOffset(request.Now ?? DateTime.UtcNow).ToUnixTimeMilliseconds());
        writer.WriteNumber("seed", BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(request.Seed))));
        writer.WriteNumber("timeoutMs", limits.TimeoutMs);
        writer.WriteNumber("memoryMb", limits.MemoryMb);
        writer.WriteNumber("maxStatements", limits.MaxStatements);
        writer.WriteNumber("maxOutputBytes", limits.MaxOutputBytes);
        writer.WriteNumber("maxCallInputBytes", options.MaxCallInputBytes);
    }

    private async Task AnswerAsync(JsonElement message, CancellationToken ct)
    {
        if (Text(message, "function") is not { } name || Property(message, "input") is not { } input)
            throw new ScriptEndedException(AgentScriptReasons.ProtocolViolation);
        if (!toolsByJavaScriptName.TryGetValue(name, out var tool))
            throw new ScriptEndedException(AgentScriptReasons.FunctionNotDeclared);
        if (Calls >= limits.MaxCalls)
            throw new ScriptEndedException(AgentScriptReasons.TooManyCalls);
        if (!IsStorable(input, options.MaxCallInputBytes))
            throw new ScriptEndedException(AgentScriptReasons.CallInputInvalid);

        Calls++;
        var result = await CallAsync(tool, input, ct);
        if (result.Outcome == AgentStepOutcome.NeedsConfirmation)
            throw new ScriptEndedException(AgentScriptReasons.NeedsConfirmation);
        if (result.Output is { ValueKind: not JsonValueKind.Undefined } output && Encoding.UTF8.GetByteCount(output.GetRawText()) > options.MaxToolResultBytes)
            throw new ScriptEndedException(AgentScriptReasons.ToolResultTooLarge);

        await host.SendAsync(writer => WriteReply(writer, result), ComputingLeft, ct);
    }

    private async Task<AgentToolResult> CallAsync(string tool, JsonElement input, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var left = TimeSpan.FromMilliseconds(options.MaxToolWaitMs) - _waitingForTools.Elapsed;
        deadline.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        _waitingForTools.Start();
        try
        {
            // Awaited to its end even after the deadline: a write that is still rolling back must not outlive the run.
            return await callTool(tool, input, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ScriptEndedException(AgentScriptReasons.ToolTimeout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The function {Tool} called by a script failed.", tool);
            throw new ScriptEndedException(AgentScriptReasons.ToolFailed);
        }
        finally
        {
            _waitingForTools.Stop();
        }
    }

    private static void WriteReply(Utf8JsonWriter writer, AgentToolResult result)
    {
        if (result.Outcome is AgentStepOutcome.Rejected or AgentStepOutcome.Failed)
        {
            writer.WriteString("kind", result.Outcome == AgentStepOutcome.Rejected ? "rejected" : "failed");
            // The script can read this text and return it: only a code may pass, never a message.
            writer.WriteString("code", result.ReasonCode is { } code && ReasonCode().IsMatch(code) ? code : UnnamedToolError);
            return;
        }

        writer.WriteString("kind", "value");
        writer.WritePropertyName("value");
        WriteValue(writer, result.Output ?? default);
    }

    private JsonElement Output(JsonElement message)
    {
        if (Property(message, "line") is { ValueKind: JsonValueKind.Number } line && line.TryGetInt32(out var number))
            Line = number;
        if (Line is { } at && Property(message, "column") is { ValueKind: JsonValueKind.Number } column && column.TryGetInt32(out var position))
            StoppedAt = new AgentScriptPosition(at, position);
        var reason = Text(message, "code");
        if (reason != AgentScriptReasons.Ok)
            throw new ScriptEndedException(reason is not null && AgentScriptReasons.ReportedByScriptProcess.Contains(reason) ? reason : AgentScriptReasons.ProtocolViolation);
        if (Property(message, "output") is not { } output)
            throw new ScriptEndedException(AgentScriptReasons.ProtocolViolation);
        if (Encoding.UTF8.GetByteCount(output.GetRawText()) > limits.MaxOutputBytes)
            throw new ScriptEndedException(AgentScriptReasons.OutputTooLarge);
        return IsStorable(output, limits.MaxOutputBytes) ? output : throw new ScriptEndedException(AgentScriptReasons.OutputInvalid);
    }

    private static JsonElement? Property(JsonElement message, string name)
    {
        try
        {
            return message.TryGetProperty(name, out var value) ? value : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement message, string name)
    {
        try
        {
            return Property(message, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // JavaScript strings may hold halves of a character and the zero character, which neither .NET readers nor PostgreSQL accept.
    private static bool IsStorable(JsonElement value, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(value.GetRawText());
        if (bytes.Length > maxBytes)
            return false;
        var reader = new Utf8JsonReader(bytes);
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && reader.ValueIsEscaped && reader.GetString()!.Contains('\0'))
                    return false;
            }

            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
            writer.WriteNullValue();
        else
            value.WriteTo(writer);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReasonCode();
}
