using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

internal static class LlmHeaders
{
    public static void Apply(HttpRequestMessage request, string type, string key)
    {
        if (type == LlmEndpoint.Messages)
        {
            request.Headers.Add("x-api-key", key);
            request.Headers.Add("anthropic-version", "2023-06-01");
        }
        else if (type is LlmEndpoint.Gemini or LlmEndpoint.Interactions)
        {
            request.Headers.Add("x-goog-api-key", key);
            if (type == LlmEndpoint.Interactions) request.Headers.Add("Api-Revision", "2026-05-20");
        }
        else request.Headers.Authorization = new("Bearer", key);
    }
}
