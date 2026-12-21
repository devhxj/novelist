using Novelist.Contracts.App;

namespace Novelist.Core.App;

public interface ILlmConfigurationService
{
    ValueTask<LlmConfigViewPayload> GetConfigAsync(CancellationToken cancellationToken);

    ValueTask SaveConfigAsync(LlmConfigViewPayload input, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<AvailableModelPayload>> GetModelsAsync(CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<ModelInfoPayload>> DiscoverModelsAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<ModelInfoPayload>> DiscoverModelsAsync(
        string baseUrl, string apiKey, string endpointType, CancellationToken cancellationToken)
        => DiscoverModelsAsync(baseUrl, apiKey, cancellationToken);

    ValueTask TestConnectionAsync(TestConnectionPayload input, CancellationToken cancellationToken);

    ValueTask TestToolsAsync(TestConnectionPayload input, CancellationToken cancellationToken) =>
        throw new NotSupportedException("此客户端不支持工具检测。");
}
