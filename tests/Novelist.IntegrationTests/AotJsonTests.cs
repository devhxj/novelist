using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class AotJsonTests
{
    [Fact]
    public async Task RequestAndElementKeepTheSameWireFormatAfterSourceDisposal()
    {
        var node = new JsonObject { ["value"] = "甲" };
        var owner = new JsonArray(node);
        JsonElement element;
        HttpContent content;
        const string expected = """{"name":"\u4E59\u002B","args":[{"value":"\u7532"},null,{"code":1.20}],"bytes":"\u002B///","missing":null}""";
        using (var source = JsonDocument.Parse("""{"code":1.20}"""))
        {
            var payload = new Dictionary<string, object?>
            {
                ["name"] = "乙+",
                ["args"] = new object?[] { node, null, source.RootElement },
                ["bytes"] = new byte[] { 251, 255, 255 },
                ["missing"] = null
            };
            Assert.Equal(expected, AotJson.Serialize(payload));
            element = AotJson.SerializeToElement(payload);
            content = AotJson.CreateContent(payload);
        }

        using (content)
        {
            Assert.Same(owner, node.Parent);
            node["value"] = "变更";
            Assert.Equal(expected, element.GetRawText());
            Assert.Equal("application/json; charset=utf-8", content.Headers.ContentType?.ToString());
            Assert.Equal(Encoding.UTF8.GetBytes(expected), await content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public void PromptOmitsOnlyNullDictionaryFieldsAndPreservesArrayPositions()
    {
        var fields = new OrderedDictionary { [1L] = "覆盖前", ["1"] = "中文&+", ["skip"] = null };
        var payload = new Dictionary<string, object?>
        {
            ["omit"] = null,
            ["array"] = new object?[] { null, fields, new Dictionary<string, object?> { ["skip"] = null } },
            ["element"] = JsonElement.Parse("""{"keep":null}"""),
            ["node"] = JsonNode.Parse("""{"keep":null}""")
        };

        Assert.Equal("""{"array":[null,{"1":"中文&+"},{}],"element":{"keep":null},"node":{"keep":null}}""",
            AotJson.SerializePrompt(payload));
    }

    [Fact]
    public void ScalarsKeepTheirTypesAndPrecision()
    {
        var payload = new Dictionary<string, object?>
        {
            ["numbers"] = new object[] { (byte)1, (sbyte)-2, (short)-3, (ushort)4, -5, 6u,
                long.MinValue, ulong.MaxValue, 0.5f, 0.25d, 1.200m },
            ["values"] = new object[] { true, Guid.Empty, DateTime.UnixEpoch, DateTimeOffset.UnixEpoch.ToOffset(TimeSpan.FromHours(8)) }
        };

        Assert.Equal("""{"numbers":[1,-2,-3,4,-5,6,-9223372036854775808,18446744073709551615,0.5,0.25,1.200],"values":[true,"00000000-0000-0000-0000-000000000000","1970-01-01T00:00:00Z","1970-01-01T08:00:00+08:00"]}""",
            AotJson.Serialize(payload));
    }

    [Fact]
    public void UnsupportedValuesAndCyclesFailWithoutAffectingLaterRequests()
    {
        var payload = new Dictionary<string, object?> { ["bad"] = new object() };
        Assert.Throws<NotSupportedException>(() => AotJson.Serialize(payload));
        payload["bad"] = default(JsonElement);
        Assert.Throws<InvalidOperationException>(() => AotJson.Serialize(payload));
        payload["bad"] = double.NaN;
        Assert.Throws<ArgumentException>(() => AotJson.Serialize(payload));
        payload["bad"] = payload;
        Assert.Throws<JsonException>(() => AotJson.Serialize(payload));
        payload.Clear();
        Assert.Equal("{}", AotJson.Serialize(payload));
    }
}
