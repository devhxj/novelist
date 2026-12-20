using System.Text.Json;
using Novelist.Contracts.Bridge;

namespace Novelist.Core.Bridge;

internal static class BridgePayloadJson
{
    public static T? DeserializeObject<T>(JsonElement value)
    {
        return JsonSerializer.Deserialize(value, BridgeJsonContext.Default.Options.GetTypeInfo<T>());
    }

    public static string Serialize(BridgeResponse response)
    {
        return JsonSerializer.Serialize(response, BridgeJsonContext.Default.BridgeResponse);
    }
}
