using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Casazen.Tests.Integration.Platform.Telemetry;

internal sealed record OtlpSpan(
    string Scope, string TraceId, string SpanId, string ParentId, string TraceState, string Name, IReadOnlyDictionary<string, string> Attributes, int Events, IReadOnlyList<OtlpLink> Links,
    string StatusMessage, IReadOnlyDictionary<string, string> Resource)
{
    public string? this[string key] => Attributes.GetValueOrDefault(key);
}

internal sealed record OtlpLink(string TraceId, string SpanId, int Attributes);

internal sealed record OtlpPoint(string Scope, string Metric, IReadOnlyDictionary<string, string> Attributes, double Value, IReadOnlyDictionary<string, string> Resource);

internal sealed record OtlpLog(string Scope, string Body, string Severity, IReadOnlyDictionary<string, string> Attributes, string TraceId, IReadOnlyDictionary<string, string> Resource);

/// <summary>Reads the messages of the protocol by the numbers of their fields (opentelemetry-proto), without the types of the library that wrote them.</summary>
internal static class OtlpReader
{
    public static IEnumerable<OtlpSpan> Spans(byte[] body) =>
        from resource in ProtoMessage.Parse(body).Messages(1)
        let about = About(resource)
        from scope in resource.Messages(2)
        from span in scope.Messages(2)
        select new OtlpSpan(
            NameOf(scope), span.Hex(1), span.Hex(2), span.Hex(4), span.Text(3), span.Text(5), Attributes(span, 9), span.Messages(11).Count(),
            [.. span.Messages(13).Select(link => new OtlpLink(link.Hex(1), link.Hex(2), link.Messages(4).Count()))], span.Messages(15).Select(status => status.Text(2)).FirstOrDefault() ?? string.Empty, about);

    public static IEnumerable<OtlpPoint> Points(byte[] body) =>
        from resource in ProtoMessage.Parse(body).Messages(1)
        let about = About(resource)
        from scope in resource.Messages(2)
        from metric in scope.Messages(2)
        from point in metric.Messages(5).Concat(metric.Messages(7)).SelectMany(data => data.Messages(1)).Select(point => (Labels: Attributes(point, 7), Value: point.Real(4) + point.Whole(6)))
            .Concat(metric.Messages(9).SelectMany(data => data.Messages(1)).Select(point => (Labels: Attributes(point, 9), Value: (double)point.Whole(4))))
        select new OtlpPoint(NameOf(scope), metric.Text(1), point.Labels, point.Value, about);

    public static IEnumerable<OtlpLog> Logs(byte[] body) =>
        from resource in ProtoMessage.Parse(body).Messages(1)
        let about = About(resource)
        from scope in resource.Messages(2)
        from log in scope.Messages(2)
        select new OtlpLog(NameOf(scope), log.Messages(5).Select(Value).FirstOrDefault() ?? string.Empty, log.Text(3), Attributes(log, 6), log.Hex(9), about);

    private static IReadOnlyDictionary<string, string> About(ProtoMessage resource) => resource.Messages(1).Select(about => Attributes(about, 1)).FirstOrDefault() ?? new Dictionary<string, string>();

    private static string NameOf(ProtoMessage scope) => scope.Messages(1).Select(about => about.Text(1)).FirstOrDefault() ?? string.Empty;

    private static Dictionary<string, string> Attributes(ProtoMessage from, int field) =>
        from.Messages(field).ToDictionary(pair => pair.Text(1), pair => pair.Messages(2).Select(Value).FirstOrDefault() ?? string.Empty, StringComparer.Ordinal);

    private static string Value(ProtoMessage any) =>
        any.Has(1) ? any.Text(1)
        : any.Has(2) ? any.Whole(2) == 1 ? "true" : "false"
        : any.Has(3) ? any.Whole(3).ToString(CultureInfo.InvariantCulture)
        : any.Has(4) ? any.Real(4).ToString(CultureInfo.InvariantCulture)
        : string.Join(',', any.Messages(5).SelectMany(list => list.Messages(1)).Select(Value));
}

internal sealed class ProtoMessage
{
    private readonly List<(int Field, ulong Number, byte[]? Bytes)> _fields = [];

    public static ProtoMessage Parse(byte[] bytes)
    {
        var message = new ProtoMessage();
        for (var at = 0; at < bytes.Length;)
        {
            var key = Varint(bytes, ref at);
            var field = (int)(key >> 3);
            switch (key & 7)
            {
                case 0:
                    message._fields.Add((field, Varint(bytes, ref at), null));
                    break;
                case 1:
                    message._fields.Add((field, BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at)), null));
                    at += 8;
                    break;
                case 2:
                    var length = (int)Varint(bytes, ref at);
                    message._fields.Add((field, 0, bytes[at..(at + length)]));
                    at += length;
                    break;
                case 5:
                    message._fields.Add((field, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)), null));
                    at += 4;
                    break;
                default:
                    throw new InvalidDataException($"The wire type {key & 7} is not of this protocol.");
            }
        }

        return message;
    }

    public bool Has(int field) => _fields.Exists(known => known.Field == field);

    public IEnumerable<ProtoMessage> Messages(int field) => _fields.Where(known => known.Field == field && known.Bytes is not null).Select(known => Parse(known.Bytes!));

    public string Text(int field) => Bytes(field) is { } bytes ? Encoding.UTF8.GetString(bytes) : string.Empty;

    public string Hex(int field) => Bytes(field) is { } bytes ? Convert.ToHexStringLower(bytes) : string.Empty;

    public long Whole(int field) => (long)_fields.LastOrDefault(known => known.Field == field).Number;

    public double Real(int field) => BitConverter.UInt64BitsToDouble(_fields.LastOrDefault(known => known.Field == field).Number);

    private byte[]? Bytes(int field) => _fields.LastOrDefault(known => known.Field == field).Bytes;

    private static ulong Varint(byte[] bytes, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var next = bytes[at++];
            value |= (ulong)(next & 0x7F) << shift;
            if ((next & 0x80) == 0)
                return value;
        }
    }
}
