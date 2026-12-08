using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShiroBot.Plugin.RawMsg;

/// <summary>
///     按运行时类型递归输出对象的公开属性，多态消息段也能显示子类型字段。
/// </summary>
internal static class ObjectDumper
{
    private const int MaxDepth = 8;
    private const int MaxItems = 50;

    public static string Dump(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value, 0, new HashSet<object>(ReferenceEqualityComparer.Instance));
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? value, int indent, HashSet<object> visiting)
    {
        if (TryScalar(value, out var scalar))
        {
            sb.Append(scalar);
            return;
        }

        var obj = value!;
        if (indent >= MaxDepth || !visiting.Add(obj))
        {
            sb.Append($"<{TypeName(obj.GetType())} …>");
            return;
        }

        try
        {
            if (obj is IDictionary dict)
                WriteDictionary(sb, dict, indent, visiting);
            else if (obj is IEnumerable list)
                WriteList(sb, list, indent, visiting);
            else
                WriteObject(sb, obj, indent, visiting);
        }
        finally
        {
            visiting.Remove(obj);
        }
    }

    private static void WriteObject(StringBuilder sb, object obj, int indent, HashSet<object> visiting)
    {
        var type = obj.GetType();
        sb.Append(TypeName(type));
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.Name != "EqualityContract")
            .ToArray();
        if (props.Length == 0) return;

        sb.Append(" {");
        foreach (var prop in props)
        {
            object? propValue;
            try
            {
                propValue = prop.GetValue(obj);
            }
            catch (Exception ex)
            {
                propValue = $"<{(ex.InnerException ?? ex).GetType().Name}>";
            }

            sb.AppendLine().Append(Pad(indent + 1)).Append(prop.Name).Append(": ");
            Write(sb, propValue, indent + 1, visiting);
        }

        sb.AppendLine().Append(Pad(indent)).Append('}');
    }

    private static void WriteList(StringBuilder sb, IEnumerable list, int indent, HashSet<object> visiting)
    {
        var items = list.Cast<object?>().Take(MaxItems + 1).ToList();
        if (items.Count == 0)
        {
            sb.Append("[]");
            return;
        }

        sb.Append('[');
        for (var i = 0; i < Math.Min(items.Count, MaxItems); i++)
        {
            sb.AppendLine().Append(Pad(indent + 1)).Append($"[{i}] ");
            Write(sb, items[i], indent + 1, visiting);
        }

        if (items.Count > MaxItems) sb.AppendLine().Append(Pad(indent + 1)).Append("…");
        sb.AppendLine().Append(Pad(indent)).Append(']');
    }

    private static void WriteDictionary(StringBuilder sb, IDictionary dict, int indent, HashSet<object> visiting)
    {
        if (dict.Count == 0)
        {
            sb.Append("{}");
            return;
        }

        sb.Append('{');
        var n = 0;
        foreach (DictionaryEntry entry in dict)
        {
            if (n++ >= MaxItems)
            {
                sb.AppendLine().Append(Pad(indent + 1)).Append('…');
                break;
            }

            sb.AppendLine().Append(Pad(indent + 1)).Append(entry.Key).Append(": ");
            Write(sb, entry.Value, indent + 1, visiting);
        }

        sb.AppendLine().Append(Pad(indent)).Append('}');
    }

    private static bool TryScalar(object? value, out string text)
    {
        switch (value)
        {
            case null:
                text = "null";
                return true;
            case string s:
                text = Quote(s);
                return true;
            case bool b:
                text = b ? "true" : "false";
                return true;
            case Enum e:
                text = $"{e} ({Convert.ToInt64(e)})";
                return true;
            case DateTimeOffset dto:
                text = dto.ToString("yyyy-MM-dd HH:mm:ss.fff zzz");
                return true;
            case DateTime dt:
                text = dt.ToString("yyyy-MM-dd HH:mm:ss.fff");
                return true;
            case byte[] bytes:
                text = $"byte[{bytes.Length}]";
                return true;
            case ReadOnlyMemory<byte> mem:
                text = $"byte[{mem.Length}]";
                return true;
            case JsonElement json:
                text = json.GetRawText();
                return true;
            case JsonNode node:
                text = node.ToJsonString();
                return true;
            case Delegate or Type or Stream or Task:
                text = $"<{TypeName(value.GetType())}>";
                return true;
        }

        var type = value.GetType();
        if (type.IsPrimitive || value is decimal or Guid or TimeSpan or Uri or char)
        {
            text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            return true;
        }

        text = "";
        return false;
    }

    private static string Quote(string s) => "\"" + s.Replace("\n", "\\n").Replace("\r", "\\r") + "\"";

    private static string Pad(int indent) => new(' ', indent * 2);

    private static string TypeName(Type type)
    {
        if (!type.IsGenericType) return type.Name;
        var name = type.Name[..type.Name.IndexOf('`')];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(TypeName))}>";
    }
}
