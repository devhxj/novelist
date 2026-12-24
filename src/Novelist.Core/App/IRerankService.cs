using Novelist.Contracts.App;

namespace Novelist.Core.App;

public interface IRerankService : IDisposable
{
    ValueTask<RerankConfigPayload> GetConfigAsync(CancellationToken token);
    ValueTask SaveConfigAsync(RerankConfigPayload config, CancellationToken token);
    Task TestAsync(RerankConfigPayload config, CancellationToken token);
    Task DownloadAsync(IProgress<int> progress, CancellationToken token);
    bool IsInstalled(string directory);
    Task<double[]> ScoreAsync(RerankConfigPayload config, string query, string[] documents, CancellationToken token);
}
