using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Trpc.Msg.Olpush;

namespace ShiroBot.Plugin.RawMsg;

internal sealed record ProtobufCard(string Title, string Content, string Footer);

internal static class ProtobufViews
{
    private const int MaxRawBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, MaxDepth = 256 };
    private static readonly Regex OriginalBytesPattern = new(
        @"(?:^-- 原始 Msg / Base64 --\r?\n|^Original (?:bytes|base64):\s*)([A-Za-z0-9+/]+={0,2})\s*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool TryCreate(string report, out IReadOnlyList<ProtobufCard> cards)
    {
        cards = [];
        var match = OriginalBytesPattern.Match(report);
        if (!match.Success || match.Groups[1].Length > (MaxRawBytes + 2) / 3 * 4) return false;
        try
        {
            var bytes = Convert.FromBase64String(match.Groups[1].Value);
            if (bytes.Length is 0 or > MaxRawBytes) return false;
            var remaining = 100000;
            using var input = new CodedInputStream(bytes);
            var (annotated, numeric) = Decode(input, Msg.Descriptor, 0, ref remaining);
            cards =
            [
                new("Protobuf Annotated JSON", annotated.ToJsonString(JsonOptions), "Annotated PB"),
                new("Protobuf Decoded JSON", numeric.ToJsonString(JsonOptions), "Decoded JSON"),
                new("Protobuf Raw Hex", Convert.ToHexString(bytes), "Raw Hex")
            ];
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidProtocolBufferException or InvalidDataException)
        {
            return false;
        }
    }

    // Decode the wire directly so repeated occurrences and fields absent from NtProto are retained.
    private static (JsonObject Annotated, JsonObject Numeric) Decode(CodedInputStream input,
        MessageDescriptor? schema, int depth, ref int remaining, int? groupNumber = null)
    {
        if (depth >= 64) throw new InvalidDataException("Protobuf 嵌套超过 64 层");
        var fields = new JsonArray();
        var numeric = new JsonObject();
        var occurrences = new HashSet<string>();
        while (!input.IsAtEnd)
        {
            if (--remaining < 0) throw new InvalidDataException("Protobuf 字段超过 100000 个");
            var tag = input.ReadTag();
            var number = WireFormat.GetTagFieldNumber(tag);
            var wire = WireFormat.GetTagWireType(tag);
            if (number == 0) throw new InvalidDataException("无效 Protobuf 字段号");
            if (wire == WireFormat.WireType.EndGroup)
            {
                if (number != groupNumber) throw new InvalidDataException("Protobuf group 结束字段不匹配");
                return (Annotated(schema, fields), numeric);
            }

            var field = schema?.FindFieldByNumber(number);
            JsonNode? value;
            JsonNode? annotatedValue;
            if (wire == WireFormat.WireType.LengthDelimited)
            {
                var data = input.ReadBytes().ToByteArray();
                if (field?.FieldType == FieldType.Message)
                {
                    using var child = new CodedInputStream(data);
                    var decoded = Decode(child, field.MessageType, depth + 1, ref remaining);
                    value = decoded.Numeric;
                    annotatedValue = decoded.Annotated;
                }
                else if (field is { IsRepeated: true } && field.FieldType is not (FieldType.String or FieldType.Bytes or FieldType.Group))
                {
                    using var packed = new CodedInputStream(data);
                    var values = new JsonArray();
                    while (!packed.IsAtEnd)
                    {
                        if (--remaining < 0) throw new InvalidDataException("Protobuf 字段超过 100000 个");
                        values.Add(ReadScalar(packed, ScalarWireType(field), field));
                    }
                    value = values;
                    annotatedValue = values.DeepClone();
                }
                else
                {
                    var text = ReadText(data);
                    value = JsonValue.Create(text ?? Convert.ToHexString(data));
                    annotatedValue = field?.FieldType == FieldType.String && text is not null
                        ? JsonValue.Create(text)
                        : new JsonObject { ["text"] = text, ["hex"] = Convert.ToHexString(data),
                            ["base64"] = Convert.ToBase64String(data) };
                }
            }
            else if (wire == WireFormat.WireType.StartGroup)
            {
                var child = Decode(input, null, depth + 1, ref remaining, number);
                value = child.Numeric;
                annotatedValue = child.Annotated;
            }
            else
            {
                value = ReadScalar(input, wire, field);
                annotatedValue = value?.DeepClone();
            }

            fields.Add(new JsonObject { ["number"] = number, ["name"] = field?.Name ?? "unknown",
                ["type"] = field?.FieldType == FieldType.Message ? field.MessageType.FullName : field?.FieldType.ToString() ?? "unknown",
                ["wireType"] = wire.ToString(), ["value"] = annotatedValue });
            var key = number.ToString(CultureInfo.InvariantCulture);
            if (!numeric.TryGetPropertyValue(key, out var existing))
                numeric[key] = value;
            else if (occurrences.Add(key))
            {
                numeric.Remove(key);
                numeric[key] = new JsonArray(existing, value);
            }
            else
                numeric[key]!.AsArray().Add(value);
        }
        if (groupNumber is not null) throw new InvalidDataException("Protobuf group 未结束");
        return (Annotated(schema, fields), numeric);
    }

    private static JsonObject Annotated(MessageDescriptor? schema, JsonArray fields) => new()
    {
        ["$schema"] = schema?.FullName ?? "protobuf.unknown", ["fields"] = fields
    };

    private static JsonNode ReadScalar(CodedInputStream input, WireFormat.WireType wire, FieldDescriptor? field)
    {
        if (wire == WireFormat.WireType.Varint)
        {
            var value = input.ReadUInt64();
            return field?.FieldType switch
            {
                FieldType.Bool => JsonValue.Create(value != 0),
                FieldType.Int32 or FieldType.Enum => JsonValue.Create(unchecked((int)value)),
                FieldType.Int64 => JsonValue.Create(unchecked((long)value)),
                FieldType.SInt32 => JsonValue.Create(unchecked((int)((value >> 1) ^ (0UL - (value & 1))))),
                FieldType.SInt64 => JsonValue.Create(unchecked((long)((value >> 1) ^ (0UL - (value & 1))))),
                _ => JsonValue.Create(value)
            };
        }
        if (wire == WireFormat.WireType.Fixed32)
        {
            var value = input.ReadFixed32();
            return field?.FieldType switch
            {
                FieldType.SFixed32 => JsonValue.Create(unchecked((int)value)),
                FieldType.Float => FloatNode(BitConverter.UInt32BitsToSingle(value)),
                _ => JsonValue.Create(value)
            };
        }
        if (wire == WireFormat.WireType.Fixed64)
        {
            var value = input.ReadFixed64();
            return field?.FieldType switch
            {
                FieldType.SFixed64 => JsonValue.Create(unchecked((long)value)),
                FieldType.Double => FloatNode(BitConverter.UInt64BitsToDouble(value)),
                _ => JsonValue.Create(value)
            };
        }
        throw new InvalidDataException($"不支持的 Protobuf 线类型 {(int)wire}");
    }

    private static JsonNode FloatNode(double value) => double.IsFinite(value)
        ? JsonValue.Create(value) : JsonValue.Create(value.ToString(CultureInfo.InvariantCulture));

    private static WireFormat.WireType ScalarWireType(FieldDescriptor field) => field.FieldType switch
    {
        FieldType.Double or FieldType.Fixed64 or FieldType.SFixed64 => WireFormat.WireType.Fixed64,
        FieldType.Float or FieldType.Fixed32 or FieldType.SFixed32 => WireFormat.WireType.Fixed32,
        _ => WireFormat.WireType.Varint
    };

    private static string? ReadText(byte[] bytes)
    {
        try
        {
            var text = Utf8.GetString(bytes);
            return text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }
}
