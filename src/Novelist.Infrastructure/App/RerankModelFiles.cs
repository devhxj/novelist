using System.Security.Cryptography;

namespace Novelist.Infrastructure.App;

internal static class RerankModelFiles
{
    private static readonly (string Path, long Size, string Hash)[] Files =
    [
        ("onnx/model_int8.onnx", 278825308, "2059d8ef0b6e935b4845e11b38c9af9e9e2e7b91f69fc99efe03254e0a7da8d3"),
        ("sentencepiece.bpe.model", 5069051, "cfc8146abe2a0488e9e2a0c56de7952f7c11ab059eca145a0a727afce0db2865")
    ];

    public static bool IsInstalled(string directory) => Files.All(file =>
        new FileInfo(Path.Combine(directory, Path.GetFileName(file.Path))) is { Exists: true } info && info.Length == file.Size);

    public static async Task VerifyAsync(string directory, CancellationToken token)
    {
        foreach (var file in Files)
        {
            await using var stream = File.OpenRead(Path.Combine(directory, Path.GetFileName(file.Path)));
            if (stream.Length != file.Size ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != file.Hash)
                throw new InvalidDataException("重排文件校验失败，请选择 BGE Reranker Base INT8 模型目录或重新下载。");
        }
    }

    public static async Task DownloadAsync(string directory, IProgress<int> progress, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false, MaxAutomaticRedirections = 5, ConnectTimeout = TimeSpan.FromSeconds(20)
        });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Novelist/1.0");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var total = Files.Sum(f => f.Size);
        long downloaded = 0;
        int last = -1;
        foreach (var file in Files)
        {
            var target = Path.Combine(directory, Path.GetFileName(file.Path));
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using var response = await client.GetAsync(
                    "https://modelscope.cn/models/Xenova/bge-reranker-base/resolve/master/" + file.Path,
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    var buffer = new byte[81920];
                    int n;
                    while ((n = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
                    {
                        if (output.Position + n > file.Size) throw new InvalidDataException("模型大小异常。");
                        await output.WriteAsync(buffer.AsMemory(0, n), timeout.Token).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, n);
                        downloaded += n;
                        var percent = (int)(downloaded * 100 / total);
                        if (last != percent) progress.Report(last = percent);
                    }
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Hash)
                    throw new InvalidDataException("重排模型校验失败，请重新下载。");
                timeout.Token.ThrowIfCancellationRequested();
                File.Move(temp, target, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }
}
