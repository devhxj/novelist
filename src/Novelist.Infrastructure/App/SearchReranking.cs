using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Core.Diagnostics;

namespace Novelist.Infrastructure.App;

internal sealed class SearchReranking(IRerankService? service, RerankConfigPayload config)
{
    public bool Enabled => config.Provider != "off";

    public int FetchCount(int original) => Enabled ? config.Candidates : original;

    public int ReturnCount(int original, int callerLimit = int.MaxValue) =>
        Enabled ? Math.Min(config.ReturnCount, callerLimit) : original;

    public static async ValueTask<SearchReranking> PrepareAsync(IRerankService? service, CancellationToken token)
    {
        if (service is not null)
        {
            try { return new(service, await service.GetConfigAsync(token)); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                AppLog.Warning($"重排配置不可用，沿用原始排序。{ex.GetType().Name}");
            }
        }
        token.ThrowIfCancellationRequested();
        return new(null, new());
    }

    // 保留同分时的召回顺序。模型仅提供索引和分数，返回文本始终取自本地候选。
    public async ValueTask<(T Hit, double? Score)[]> RankAsync<T>(
        string query, IEnumerable<T> ordered, Func<T, string> text, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var candidates = ordered.Take(FetchCount(limit)).ToArray();
        if (service is not null && Enabled && candidates.Length > 1)
        {
            try
            {
                // 用户在召回期间关闭或更换服务时，不能继续将正文发往旧地址。
                if (await service.GetConfigAsync(token) == config)
                {
                    var documents = candidates.Select(text).ToArray();
                    var scores = await service.ScoreAsync(config, query, documents, token);
                    token.ThrowIfCancellationRequested();
                    return candidates.Select((hit, index) =>
                            (Hit: hit, Score: (double?)scores[index]))
                        .OrderByDescending(item => item.Score).Take(limit).ToArray();
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                AppLog.Warning($"重排失败，沿用原始排序。{ex.GetType().Name}");
            }
        }
        token.ThrowIfCancellationRequested();
        return candidates.Take(limit).Select(hit => (hit, (double?)null)).ToArray();
    }
}
