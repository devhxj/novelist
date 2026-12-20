using System.Collections;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Novelist.Infrastructure.App;

/// <summary>
/// 将运行时键值负载显式转换为 JsonNode，避免 NativeAOT 下反射序列化动态对象。
/// 仅支持应用内实际使用的标量、JsonElement、字典与集合。
/// </summary>
internal static class AotJson
{
    public static string Serialize(IReadOnlyDictionary<string, object?> payload)
        => JsonSerializer.Serialize(ToObject(payload), FileSystemCompactJsonContext.Default.JsonObject);

    public static JsonElement SerializeToElement(IReadOnlyDictionary<string, object?> payload)
        => JsonSerializer.SerializeToElement(ToObject(payload), FileSystemCompactJsonContext.Default.JsonObject);

    private static readonly JsonSerializerOptions PromptOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // JsonNode 写出时不会应用 WhenWritingNull。构建提示词时跳过空字段，保留数组中的空位。
    public static string SerializePrompt(IReadOnlyDictionary<string, object?> payload)
        => ToObject(payload, omitNulls: true).ToJsonString(PromptOptions);

    public static JsonElement EmptyObjectElement()
        => JsonSerializer.SerializeToElement(new JsonObject(), FileSystemCompactJsonContext.Default.JsonObject);

    private static JsonObject ToObject(IEnumerable<KeyValuePair<string, object?>> values, bool omitNulls = false)
    {
        var result = new JsonObject();
        foreach (var (key, value) in values)
        {
            if (!omitNulls || value is not null)
            {
                result[key] = ToNode(value, omitNulls);
            }
        }

        return result;
    }

    private static JsonObject ToObject(IDictionary values, bool omitNulls)
    {
        var result = new JsonObject();
        foreach (DictionaryEntry entry in values)
        {
            if (!omitNulls || entry.Value is not null)
            {
                result[entry.Key.ToString() ?? string.Empty] = ToNode(entry.Value, omitNulls);
            }
        }

        return result;
    }

    private static JsonNode? ToNode(object? value, bool omitNulls)
    {
        return value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            JsonElement { ValueKind: JsonValueKind.Object } element => JsonObject.Create(element),
            JsonElement { ValueKind: JsonValueKind.Array } element => JsonArray.Create(element),
            JsonElement element => JsonValue.Create(element),
            byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
            string text => JsonValue.Create(text),
            bool flag => JsonValue.Create(flag),
            byte number => JsonValue.Create(number),
            sbyte number => JsonValue.Create(number),
            short number => JsonValue.Create(number),
            ushort number => JsonValue.Create(number),
            int number => JsonValue.Create(number),
            uint number => JsonValue.Create(number),
            ulong number => JsonValue.Create(number),
            float number => JsonValue.Create(number),
            long number => JsonValue.Create(number),
            double number => JsonValue.Create(number),
            decimal number => JsonValue.Create(number),
            DateTimeOffset timestamp => JsonValue.Create(timestamp),
            DateTime timestamp => JsonValue.Create(timestamp),
            Guid identifier => JsonValue.Create(identifier),
            IReadOnlyDictionary<string, object?> dictionary => ToObject(dictionary, omitNulls),
            IDictionary<string, object?> dictionary => ToObject(dictionary, omitNulls),
            IDictionary dictionary => ToObject(dictionary, omitNulls),
            IEnumerable values => new JsonArray(values.Cast<object?>().Select(item => ToNode(item, omitNulls)).ToArray()),
            _ => throw new NotSupportedException(
                $"Unsupported JSON payload value type: {value.GetType().FullName}")
        };
    }
}
