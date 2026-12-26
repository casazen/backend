using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;

namespace Casazen.ScriptHost;

// One JSON object per line in both directions: a line break inside a string is always escaped, so no value can end a message early.
internal sealed class ParentChannel(Stream input, Stream output)
{
    // The values of the application may be as deep as its own reader allows, inside one more object.
    private static readonly JsonDocumentOptions Envelope = new() { MaxDepth = 65 };

    private readonly BlockingCollection<ToolReply> _replies = new(1);
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    public ScriptJob? ReadJob()
    {
        if (ReadLine() is not { } line)
            return null;
        using var message = JsonDocument.Parse(line, Envelope);
        var root = message.RootElement;
        return new ScriptJob(
            root.GetProperty("code").GetString()!,
            [.. root.GetProperty("functions").EnumerateArray().Select(item => item.GetString()!)],
            root.GetProperty("input").GetRawText(),
            root.GetProperty("timeZone").GetString()!,
            DateTimeOffset.FromUnixTimeMilliseconds(root.GetProperty("now").GetInt64()),
            root.GetProperty("seed").GetUInt64(),
            root.GetProperty("timeoutMs").GetInt32(),
            root.GetProperty("memoryMb").GetInt32(),
            root.GetProperty("maxStatements").GetInt32(),
            root.GetProperty("maxOutputBytes").GetInt32(),
            root.GetProperty("maxCallInputBytes").GetInt32());
    }

    public void ForwardRepliesUntilClosed()
    {
        while (ReadLine() is { } line)
        {
            using var message = JsonDocument.Parse(line, Envelope);
            var root = message.RootElement;
            _replies.Add(root.GetProperty("kind").GetString() switch
            {
                "value" => new ToolReply(ToolReplyKind.Value, root.GetProperty("value").GetRawText()),
                "rejected" => new ToolReply(ToolReplyKind.Rejected, root.GetProperty("code").GetString()!),
                _ => new ToolReply(ToolReplyKind.Failed, root.GetProperty("code").GetString()!),
            });
        }
    }

    public ToolReply Call(string function, string inputJson)
    {
        Write(writer =>
        {
            writer.WriteString("type", "call");
            writer.WriteString("function", function);
            writer.WritePropertyName("input");
            writer.WriteRawValue(inputJson, skipInputValidation: true);
        });
        return _replies.Take();
    }

    public void WriteReady() => Write(writer =>
    {
        writer.WriteString("type", "ready");
        writer.WriteString("isolation", ProcessSandbox.Name);
    });

    public void WriteRefused() => Write(writer => writer.WriteString("type", "refused"));

    public void WriteDone(ScriptOutcome outcome) => Write(writer =>
    {
        writer.WriteString("type", "done");
        writer.WriteString("code", outcome.ReasonCode);
        if (outcome.Line is { } line)
            writer.WriteNumber("line", line);
        if (outcome.Column is { } column)
            writer.WriteNumber("column", column);
        if (outcome.ReasonCode == AgentScriptReasons.Ok)
        {
            writer.WritePropertyName("output");
            writer.WriteRawValue(outcome.OutputJson!, skipInputValidation: true);
        }
    });

    private void Write(Action<Utf8JsonWriter> body)
    {
        var message = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(message))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        message.Write("\n"u8);
        output.Write(message.WrittenSpan);
        output.Flush();
    }

    private string? ReadLine()
    {
        var line = new ArrayBufferWriter<byte>();
        while (true)
        {
            var pending = _buffer.AsSpan(_start, _end - _start);
            var newLine = pending.IndexOf((byte)'\n');
            if (newLine >= 0)
            {
                line.Write(pending[..newLine]);
                _start += newLine + 1;
                return Encoding.UTF8.GetString(line.WrittenSpan);
            }

            line.Write(pending);
            _start = 0;
            _end = input.Read(_buffer);
            if (_end == 0)
                return null;
        }
    }
}
