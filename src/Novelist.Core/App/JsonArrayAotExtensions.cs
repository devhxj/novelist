using System.Text.Json.Nodes;

namespace Novelist.Core.App;

internal static class JsonArrayAotExtensions
{
    public static void AddNode(this JsonArray array, JsonNode? node)
    {
        ((IList<JsonNode?>)array).Add(node);
    }
}
