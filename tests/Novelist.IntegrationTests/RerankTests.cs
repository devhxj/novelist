using System.Net;
using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class RerankTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    private AppInitializationOptions Options => new() { ConfigDirectory = _directory };

    internal static readonly RerankConfigPayload Online = new("api", Endpoint: "https://example.invalid/v2/rerank",
        Model: "ranking", ApiKey: "test-only-secret", AllowOnline: true);

    [Fact]
    public async Task RerankSettingsAreOptInEncryptedAndIndependentOfEmbedding()
    {
        var handler = new RankingHandler();
        using var service = new RerankService(Options, handler);
        Assert.Equal("off", (await service.GetConfigAsync(default)).Provider);
        var off = await SearchReranking.PrepareAsync(service, default);
        Assert.Equal(8, off.FetchCount(8));
        Assert.Equal(8, off.ReturnCount(8));
        await Assert.ThrowsAsync<ArgumentException>(() => service.TestAsync(Online with { AllowOnline = false }, default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.TestAsync(Online with { Endpoint = "http://example.org" }, default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.TestAsync(Online with { Endpoint = "https://localhost/v2" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveConfigAsync(new("onnx"), default).AsTask());
        var saved = Online with { Candidates = 13, ReturnCount = 7, TimeoutSeconds = 8 };
        await service.SaveConfigAsync(saved, default);
        using var other = new RerankService(Options);
        Assert.Equal(saved, await other.GetConfigAsync(default));
        Assert.DoesNotContain(saved.ApiKey, await File.ReadAllTextAsync(Path.Combine(_directory, "rerank.enc")));
        Assert.False(File.Exists(Path.Combine(_directory, "embedding", "config.enc")));
        var pending = await SearchReranking.PrepareAsync(service, default);
        await other.SaveConfigAsync(new(), default);
        Assert.Empty((await service.GetConfigAsync(default)).ApiKey);
        var original = await pending.RankAsync("query", new[] { "one", "two" }, x => x, 1, default);
        Assert.Equal("one", Assert.Single(original).Hit);
        Assert.Null(handler.Documents);
    }

    [Theory]
    [InlineData(1, 1, 10)]
    [InlineData(41, 5, 10)]
    [InlineData(2, 3, 10)]
    [InlineData(30, 0, 10)]
    [InlineData(30, 21, 10)]
    [InlineData(30, 5, 0)]
    [InlineData(30, 5, 121)]
    public async Task RerankRejectsInvalidLimits(int candidates, int count, int seconds)
    {
        using var service = new RerankService(Options);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveConfigAsync(Online with
        {
            Candidates = candidates, ReturnCount = count, TimeoutSeconds = seconds
        }, default).AsTask());
        Assert.Equal("off", (await service.GetConfigAsync(default)).Provider);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"index\":1,\"relevance_score\":0.1},{\"index\":1,\"relevance_score\":0.9}]")]
    [InlineData("[{\"index\":2,\"relevance_score\":0.1},{\"index\":1,\"relevance_score\":0.9}]")]
    [InlineData("[{\"index\":0},{\"index\":1,\"relevance_score\":0.9}]")]
    [InlineData("[{\"relevance_score\":0.1},{\"index\":1,\"relevance_score\":0.9}]")]
    public async Task RerankInvalidResponseFallsBackWithoutInventingScores(string results)
    {
        var handler = new RankingHandler { Response = "{\"results\":" + results + "}" };
        using var service = new RerankService(Options, handler);
        await service.SaveConfigAsync(Online, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.TestAsync(Online, default));
        var ranking = await SearchReranking.PrepareAsync(service, default);
        var ranked = await ranking.RankAsync("查询", new[] { "甲", "乙" }, x => x, 1, default);
        Assert.Equal(("甲", (double?)null), Assert.Single(ranked));
        Assert.Equal(new[] { "甲", "乙" }, handler.Documents);
    }

    [Fact]
    public async Task RerankRejectsWrongModelBeforeNativeInference()
    {
        using var service = new RerankService(Options);
        await File.WriteAllTextAsync(Path.Combine(_directory, "model_int8.onnx"), "wrong model");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.TestAsync(new("onnx", ModelDirectory: _directory), default));
    }

    [Fact]
    public async Task RerankCapsCandidatesAndKeepsOriginalOrderForTies()
    {
        var handler = new RankingHandler
        {
            Response = """{"results":[{"index":1,"relevance_score":0.5},{"index":0,"relevance_score":0.5}]}"""
        };
        using var service = new RerankService(Options, handler);
        await service.SaveConfigAsync(Online with { Candidates = 2, ReturnCount = 1 }, default);
        var ranking = await SearchReranking.PrepareAsync(service, default);
        var results = await ranking.RankAsync("查询", new[] { "甲", "乙", "丙" }, x => x, ranking.ReturnCount(8), default);
        Assert.Equal(new[] { "甲", "乙" }, handler.Documents);
        Assert.Equal(("甲", (double?)0.5), Assert.Single(results));
    }

    [Fact]
    public async Task RerankTimeoutKeepsOrderButCallerCancellationPropagates()
    {
        var handler = new RankingHandler { Delay = true };
        using var service = new RerankService(Options, handler);
        await service.SaveConfigAsync(Online with { TimeoutSeconds = 1 }, default);
        var ranking = await SearchReranking.PrepareAsync(service, default);
        var input = new[] { "first", "second" };
        var result = await ranking.RankAsync("query", input, x => x, 2, default);
        Assert.Equal(input, result.Select(r => r.Hit));
        Assert.All(result, r => Assert.Null(r.Score));
        Assert.NotNull(handler.Documents);
        using var cts = new CancellationTokenSource();
        handler.OnSend = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ranking.RankAsync("query", input, x => x, 2, cts.Token).AsTask());
    }

    internal sealed class RankingHandler : HttpMessageHandler
    {
        internal string[]? Documents { get; private set; }
        internal string? Response { get; init; }
        internal bool Delay { get; init; }
        internal Action? OnSend { get; set; }
        internal int TopN { get; private set; }
        internal string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Authorization = request.Headers.Authorization?.ToString();
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Documents = body.RootElement.GetProperty("documents").EnumerateArray().Select(e => e.GetString()!).ToArray();
            TopN = body.RootElement.GetProperty("top_n").GetInt32();
            OnSend?.Invoke();
            if (Delay) await Task.Delay(Timeout.Infinite, token);
            var results = Enumerable.Range(0, Documents.Length).Reverse()
                .Select(index => new { index, relevance_score = index * 0.01, document = "ignored" });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Response ?? JsonSerializer.Serialize(new { results }))
            };
        }
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
