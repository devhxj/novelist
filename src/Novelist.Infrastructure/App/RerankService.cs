using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed class RerankService : IRerankService
{
    private readonly LocalBgeReranker _local = new();
    private readonly string _settings;
    private readonly string _defaultDirectory;
    private readonly HttpClient _http;

    public RerankService(AppInitializationOptions options, HttpMessageHandler? handler = null)
    {
        _settings = Path.Combine(options.ConfigDirectory, "rerank.enc");
        _defaultDirectory = Path.Combine(options.ConfigDirectory, "models", "bge-reranker-base-int8");
        _http = handler is null
            ? HttpWebFetchService.CreateDefaultHttpClient(new DnsWebHostAddressResolver(), useCookies: false)
            : new HttpClient(handler);
        _http.MaxResponseContentBufferSize = 256 * 1024;
    }

    private string DirectoryFor(string directory) =>
        string.IsNullOrWhiteSpace(directory) ? _defaultDirectory : directory.Trim();

    public bool IsInstalled(string directory) => RerankModelFiles.IsInstalled(DirectoryFor(directory));

    public async Task DownloadAsync(IProgress<int> progress, CancellationToken token)
    {
        await _local.UnloadAsync();
        await RerankModelFiles.DownloadAsync(_defaultDirectory, progress, token);
    }

    public async ValueTask<RerankConfigPayload> GetConfigAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(_settings)) return new();
        var bytes = await File.ReadAllBytesAsync(_settings, token).ConfigureAwait(false);
        return Validate(JsonSerializer.Deserialize(SettingsEncryption.Decrypt(bytes),
            FileSystemJsonContext.Default.RerankConfigPayload) ?? throw new InvalidDataException("重排配置为空。"));
    }

    public async ValueTask SaveConfigAsync(RerankConfigPayload config, CancellationToken token)
    {
        var validated = Validate(config);
        if (validated.Provider == "onnx" && !IsInstalled(validated.ModelDirectory))
            throw new InvalidOperationException("请先下载重排模型或选择含有模型和分词器的目录。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(validated, FileSystemJsonContext.Default.RerankConfigPayload);
        Directory.CreateDirectory(Path.GetDirectoryName(_settings)!);
        var temp = _settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, SettingsEncryption.Encrypt(bytes), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, _settings, overwrite: true);
        }
        finally { File.Delete(temp); }
        if (validated.Provider != "onnx") await _local.UnloadAsync();
    }

    private static RerankConfigPayload Validate(RerankConfigPayload config)
    {
        if (config.Provider == "off") return new();
        if (config.Candidates is < 2 or > 40 || config.TimeoutSeconds is < 1 or > 120)
            throw new ArgumentException("候选数应为 2–40，超时应为 1–120 秒。");
        if (config.ReturnCount is < 1 or > 20 || config.ReturnCount > config.Candidates)
            throw new ArgumentException("返回数应为 1–20，且不能超过候选数。");
        if (config.Provider == "onnx")
        {
            var path = config.ModelDirectory.Trim();
            if (path.Length > 0 && !Path.IsPathFullyQualified(path))
                throw new ArgumentException("请选择本地重排模型的绝对路径。");
            return new("onnx", config.Candidates, config.TimeoutSeconds, path, ReturnCount: config.ReturnCount);
        }
        if (config.Provider != "api" || !config.AllowOnline)
            throw new ArgumentException("在线重排需要明确允许发送查询和候选正文。");
        if (config.Endpoint.Length > 2048 || !Uri.TryCreate(config.Endpoint.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback || uri.UserInfo != "" || uri.Fragment != "" ||
            uri.Query != "" || uri.AbsolutePath == "/")
            throw new ArgumentException("请填写完整的公网 HTTPS 重排地址，不含凭据、查询参数或片段。");
        if (string.IsNullOrWhiteSpace(config.Model) || config.Model.Length > 256 ||
            config.ApiKey.Length > 4096 || config.ApiKey.Any(char.IsControl))
            throw new ArgumentException("请检查重排模型名称与 API Key。");
        return config with { Endpoint = uri.AbsoluteUri, Model = config.Model.Trim(), ApiKey = config.ApiKey.Trim(), ModelDirectory = "" };
    }

    public async Task TestAsync(RerankConfigPayload config, CancellationToken token)
    {
        await ScoreAsync(config, "他为什么离开故乡？", ["院子里桃花开了。", "他为了躲避追杀，连夜逃出了家乡。"], token);
    }

    public async Task<double[]> ScoreAsync(RerankConfigPayload config, string query, string[] documents, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        config = Validate(config);
        if (config.Provider == "off" || documents.Length == 0 || documents.Length > config.Candidates)
            throw new ArgumentException("请启用重排并检查候选数量。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));
        try
        {
            var scores = config.Provider == "onnx"
                ? await _local.ScoreAsync(DirectoryFor(config.ModelDirectory), query, documents, timeout.Token).ConfigureAwait(false)
                : await RequestAsync(config, query, documents, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return scores;
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) when (timeout.IsCancellationRequested) { throw new TimeoutException("重排超时，请减少候选数或延长超时。"); }
    }

    private async Task<double[]> RequestAsync(RerankConfigPayload config, string query, string[] documents, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, config.Endpoint)
        {
            Content = JsonContent.Create(new RerankRequest(config.Model, query, documents, documents.Length),
                HttpClientJsonContext.Default.RerankRequest)
        };
        if (config.ApiKey.Length > 0) request.Headers.Authorization = new("Bearer", config.ApiKey);
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"重排服务返回 HTTP {(int)response.StatusCode}。");
        var results = (await response.Content.ReadFromJsonAsync(HttpClientJsonContext.Default.RerankResponse, token)
            .ConfigureAwait(false))?.Results;
        if (results?.Length != documents.Length)
            throw new InvalidDataException("重排服务未返回全部候选。");
        var scores = new double[documents.Length];
        Array.Fill(scores, double.NaN);
        foreach (var item in results)
        {
            if (item?.Index is not int index || (uint)index >= scores.Length || !double.IsNaN(scores[index]) ||
                item.Score is not double score || !double.IsFinite(score))
                throw new InvalidDataException("重排服务返回了无效的索引或分数。");
            scores[index] = score;
        }
        return scores;
    }

    public void Dispose()
    {
        _http.Dispose();
        _local.Dispose();
    }

    internal sealed record RerankRequest(string Model, string Query, string[] Documents,
        [property: JsonPropertyName("top_n")] int TopN);
    internal sealed record RerankResponse(Result[]? Results);
    internal sealed record Result(int? Index, [property: JsonPropertyName("relevance_score")] double? Score);
}
