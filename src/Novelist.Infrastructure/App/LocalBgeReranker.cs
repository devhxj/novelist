using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Novelist.Infrastructure.App;

internal sealed class LocalBgeReranker : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private InferenceSession? _session;
    private SentencePieceTokenizer? _tokenizer;
    private string? _directory;
    private bool _disposed;

    public async Task<double[]> ScoreAsync(string directory, string query, string[] documents, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(async () =>
            {
                if (_directory != directory)
                {
                    Release();
                    await RerankModelFiles.VerifyAsync(directory, token).ConfigureAwait(false);
                    using var vocabulary = File.OpenRead(Path.Combine(directory, "sentencepiece.bpe.model"));
                    _tokenizer = SentencePieceTokenizer.Create(vocabulary, false, false);
                    token.ThrowIfCancellationRequested();
                    using var options = new SessionOptions { IntraOpNumThreads = Math.Min(4, Environment.ProcessorCount) };
                    _session = new InferenceSession(Path.Combine(directory, "model_int8.onnx"), options);
                    _directory = directory;
                }
                return Score(_session!, _tokenizer!, query, documents, token);
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static double[] Score(InferenceSession session, SentencePieceTokenizer tokenizer,
        string query, string[] documents, CancellationToken token)
    {
        // XLM-R 的词表相对 SentencePiece 偏移 1，未知词映射到 <unk>。
        long[] Encode(string text, int limit) => tokenizer.EncodeToIds(text, false, false)
            .Take(limit).Select(id => id == 0 ? 3L : id + 1L).ToArray();

        var question = Encode(query, 128);
        var scores = new double[documents.Length];
        using var run = new RunOptions();
        using var registration = token.Register(() => run.Terminate = true);
        for (var i = 0; i < documents.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var passage = Encode(documents[i], 512 - question.Length - 4);
            long[] ids = [0, .. question, 2, 2, .. passage, 2];
            var mask = new long[ids.Length];
            Array.Fill(mask, 1L);
            NamedOnnxValue Input(string name, long[] values) =>
                NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(values, [1, ids.Length]));
            NamedOnnxValue[] inputs = [Input("input_ids", ids), Input("attention_mask", mask)];
            using var outputs = session.Run(inputs, ["logits"], run);
            var logit = outputs.Single().AsTensor<float>().Single();
            if (!float.IsFinite(logit)) throw new InvalidDataException("重排模型返回了无效分数。");
            scores[i] = 1 / (1 + Math.Exp(-logit));
        }
        return scores;
    }

    private void Release()
    {
        _session?.Dispose();
        _session = null;
        _tokenizer = null;
        _directory = null;
    }

    public async Task UnloadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { Release(); }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        _gate.Wait();
        try { _disposed = true; Release(); }
        finally { _gate.Release(); }
    }
}
