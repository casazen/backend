using System.Buffers;
using System.Text.Json;
using Casazen.Core.Agents;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

// One JSON object per line in both directions. Whatever arrives comes from a process that runs a script: its size, shape and timing are not trusted.
internal sealed class ScriptHostChannel(Stream toHost, Stream fromHost, int maxMessageBytes)
{
    // A value as deep as the default reader allows, inside the object of the message.
    private static readonly JsonDocumentOptions Envelope = new() { MaxDepth = 65 };

    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    public async Task SendAsync(Action<Utf8JsonWriter> body, TimeSpan allowed, CancellationToken ct)
    {
        var message = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(message))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        message.Write("\n"u8);
        try
        {
            await toHost.WriteAsync(message.WrittenMemory, ct).AsTask().WaitAsync(Positive(allowed), ct);
            await toHost.FlushAsync(ct).WaitAsync(Positive(allowed), ct);
        }
        catch (TimeoutException) { throw new ScriptEndedException(AgentScriptReasons.Timeout); }
        catch (IOException) { throw new ScriptEndedException(AgentScriptReasons.Terminated); }
    }

    public async Task<JsonElement> ReceiveAsync(TimeSpan allowed, CancellationToken ct)
    {
        try
        {
            var line = await ReadLineAsync(ct).WaitAsync(Positive(allowed), ct);
            using var message = JsonDocument.Parse(line, Envelope);
            return message.RootElement.ValueKind == JsonValueKind.Object
                ? message.RootElement.Clone()
                : throw new ScriptEndedException(AgentScriptReasons.ProtocolViolation);
        }
        catch (TimeoutException) { throw new ScriptEndedException(AgentScriptReasons.Timeout); }
        catch (IOException) { throw new ScriptEndedException(AgentScriptReasons.Terminated); }
        catch (JsonException) { throw new ScriptEndedException(AgentScriptReasons.ProtocolViolation); }
    }

    private static TimeSpan Positive(TimeSpan allowed) => allowed > TimeSpan.Zero ? allowed : TimeSpan.Zero;

    private async Task<ReadOnlyMemory<byte>> ReadLineAsync(CancellationToken ct)
    {
        var line = new ArrayBufferWriter<byte>();
        while (true)
        {
            var newLine = _buffer.AsSpan(_start, _end - _start).IndexOf((byte)'\n');
            var length = newLine >= 0 ? newLine : _end - _start;
            if (line.WrittenCount + length > maxMessageBytes)
                throw new ScriptEndedException(AgentScriptReasons.ProtocolViolation);
            line.Write(_buffer.AsSpan(_start, length));
            _start += length;
            if (newLine >= 0)
            {
                _start++;
                return line.WrittenMemory;
            }

            _start = 0;
            _end = await fromHost.ReadAsync(_buffer, ct);
            if (_end == 0)
                throw new ScriptEndedException(AgentScriptReasons.Terminated);
        }
    }
}

internal sealed class ScriptEndedException(string reasonCode) : Exception
{
    public string ReasonCode { get; } = reasonCode;
}
