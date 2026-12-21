using System.Collections;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Payload = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace Novelist.Infrastructure.App;

/// <summary>在 NativeAOT 下直接写出动态负载，复用序列化器的 UTF-8 缓冲区。</summary>
internal static class AotJson
{
    private static readonly JsonTypeInfo<Payload> Standard = JsonMetadataServices.CreateValueInfo<Payload>(
        FileSystemCompactJsonContext.Default.Options, new PayloadWriter(omitNulls: false));

    private static readonly JsonTypeInfo<Payload> Prompt = JsonMetadataServices.CreateValueInfo<Payload>(
        new JsonSerializerOptions(FileSystemCompactJsonContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }, new PayloadWriter(omitNulls: true));

    private static readonly JsonElement Empty = JsonElement.Parse("{}"u8);

    public static string Serialize(Payload payload) => JsonSerializer.Serialize(payload, Standard);

    public static JsonElement SerializeToElement(Payload payload) => JsonSerializer.SerializeToElement(payload, Standard);

    public static string SerializePrompt(Payload payload) => JsonSerializer.Serialize(payload, Prompt);

    public static JsonElement EmptyObjectElement() => Empty;

    public static HttpContent CreateContent(Payload payload)
        => CreateContent(JsonSerializer.SerializeToUtf8Bytes(payload, Standard));

    public static HttpContent CreateContent(byte[] utf8Json)
    {
        var content = new ByteArrayContent(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json", "utf-8");
        return content;
    }

    private sealed class PayloadWriter(bool omitNulls) : JsonConverter<Payload>
    {
        public override Payload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Payload value, JsonSerializerOptions options)
            => WriteObject(writer, value);

        private void WriteObject(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, object?>> fields)
        {
            writer.WriteStartObject();
            foreach (var (key, value) in fields)
            {
                // 提示词只跳过字典中的空字段，数组里的 null 和已编码的 JSON 保持原样。
                if (omitNulls && value is null) continue;
                writer.WritePropertyName(key);
                WriteValue(writer, value);
            }
            writer.WriteEndObject();
        }

        private void WriteValue(Utf8JsonWriter writer, object? value)
        {
            switch (value)
            {
                case null: writer.WriteNullValue(); break;
                case JsonNode node: node.WriteTo(writer); break;
                case JsonElement element: element.WriteTo(writer); break;
                case byte[] bytes: writer.WriteStringValue(Convert.ToBase64String(bytes)); break;
                case string text: writer.WriteStringValue(text); break;
                case bool flag: writer.WriteBooleanValue(flag); break;
                case byte n: writer.WriteNumberValue(n); break;
                case sbyte n: writer.WriteNumberValue(n); break;
                case short n: writer.WriteNumberValue(n); break;
                case ushort n: writer.WriteNumberValue(n); break;
                case int n: writer.WriteNumberValue(n); break;
                case uint n: writer.WriteNumberValue(n); break;
                case long n: writer.WriteNumberValue(n); break;
                case ulong n: writer.WriteNumberValue(n); break;
                case float n: writer.WriteNumberValue(n); break;
                case double n: writer.WriteNumberValue(n); break;
                case decimal n: writer.WriteNumberValue(n); break;
                case DateTimeOffset timestamp: writer.WriteStringValue(timestamp); break;
                case DateTime timestamp: writer.WriteStringValue(timestamp); break;
                case Guid id: writer.WriteStringValue(id); break;
                case Payload fields: WriteObject(writer, fields); break;
                case IDictionary<string, object?> fields: WriteObject(writer, fields); break;
                case IDictionary dictionary:
                    // 不同类型的键转换为相同字符串时，沿用后一个值覆盖前一个值的行为。
                    var normalized = new Dictionary<string, object?>(dictionary.Count);
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        if (!omitNulls || entry.Value is not null)
                            normalized[entry.Key.ToString() ?? string.Empty] = entry.Value;
                    }
                    WriteObject(writer, normalized);
                    break;
                case IEnumerable items:
                    writer.WriteStartArray();
                    foreach (var item in items) WriteValue(writer, item);
                    writer.WriteEndArray();
                    break;
                default:
                    throw new NotSupportedException($"Unsupported JSON payload value type: {value.GetType().FullName}");
            }
        }
    }
}
