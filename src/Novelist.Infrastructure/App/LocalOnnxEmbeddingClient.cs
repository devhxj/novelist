using Microsoft.ML.Tokenizers;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Infrastructure.App;

public sealed class LocalOnnxEmbeddingClient : IEmbeddingClient, IDisposable
{
    private const int MaxBatchSize = 512;
    private const int MaxInputLength = 200_000;
    private const int MaxModelIdLength = 256;
    private const int MaxPathLength = 2_048;
    private const int DefaultMaxSequenceLength = 512;
    private const int MaxSequenceLength = 8_192;
    private const int MaxDimensions = 1_000_000;
    private const string ProviderTypeOnnx = "onnx";

    private readonly ILocalOnnxEmbeddingRunnerFactory _runnerFactory;
    // A single M3 session holds over two GiB of weights. Do not retain old models after switching.
    private readonly SemaphoreSlim _modelGate = new(1, 1);
    private LocalOnnxModel? _model;
    private bool _disposed;

    public LocalOnnxEmbeddingClient(ILocalOnnxEmbeddingRunnerFactory? runnerFactory = null)
    {
        _runnerFactory = runnerFactory ?? new LocalOnnxEmbeddingRunnerFactory();
    }

    public async ValueTask<EmbeddingBatchResult> EmbedAsync(
        IReadOnlyList<string> inputs, EmbeddingRequestOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedInputs = NormalizeInputs(inputs);
        var normalizedOptions = NormalizeOptions(options);
        await _modelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Loading and running ONNX are synchronous native calls. Keep them off the desktop UI thread.
            return await Task.Run(() => RunBatchAsync(normalizedInputs, normalizedOptions, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _modelGate.Release();
        }
    }

    private async Task<EmbeddingBatchResult> RunBatchAsync(
        IReadOnlyList<string> inputs, LocalOnnxEmbeddingOptions options, CancellationToken cancellationToken)
    {
        var m3 = BuiltinOnnxEmbeddingModel.IsM3(options.ModelId);
        if (_model?.Key != options.CacheKey)
        {
            _model?.Dispose();
            _model = null;
            Func<string, int, BertTokenizedInput> encode = m3
                ? new BgeM3Tokenizer(options.VocabPath).Encode
                : BertWordPieceTokenizer.Load(options.VocabPath).Encode;
            cancellationToken.ThrowIfCancellationRequested();
            _model = new(options.CacheKey, encode, _runnerFactory.Create(options));
        }

        var items = new List<EmbeddingItemResult>(inputs.Count);
        var tokens = 0;
        var width = options.Dimensions;
        var small = IsBuiltinModelId(options.ModelId);
        foreach (var chunk in inputs.Chunk(m3 ? 8 : small ? 16 : inputs.Count))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var encoded = chunk.Select(input => _model.Encode(PrepareInput(input, options), options.MaxSequenceLength)).ToArray();
            var tensorInputs = LocalOnnxTensorInputs.From(encoded, m3 ? 1L : null,
                trimPadding: small && _model.Runner.SupportsDynamicSequence);
            var output = await _model.Runner.RunAsync(tensorInputs, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsValidOutputShape(output, chunk.Length, tensorInputs.SequenceLength))
                throw ProviderError("ONNX embedding output shape is invalid.", retryable: false);
            width ??= output.HiddenSize;
            if (width != output.HiddenSize)
                throw ProviderError($"ONNX embedding dimensions mismatch: expected {width}, got {output.HiddenSize}.", retryable: false);

            for (var batch = 0; batch < chunk.Length; batch++)
            {
                var vector = ProjectVector(output, encoded[batch].AttentionMask, batch,
                    options.NormalizeEmbeddings, options.PoolingStrategy);
                if (vector.Any(v => !float.IsFinite(v)) || (m3 && vector.All(v => v == 0)))
                    throw ProviderError("ONNX 模型返回无效向量。", retryable: false);
                items.Add(new EmbeddingItemResult(items.Count, vector));
                tokens += encoded[batch].TokenCount;
            }
        }
        return new(options.ModelId, width!.Value, items, new EmbeddingUsage(tokens, tokens));
    }

    public void Dispose()
    {
        _modelGate.Wait();
        try
        {
            _disposed = true;
            _model?.Dispose();
            _model = null;
        }
        finally
        {
            _modelGate.Release();
        }
    }

    private static IReadOnlyList<string> NormalizeInputs(IReadOnlyList<string> inputs)
    {
        if (inputs.Count == 0)
        {
            throw new ArgumentException("At least one embedding input is required.", nameof(inputs));
        }

        if (inputs.Count > MaxBatchSize)
        {
            throw new ArgumentOutOfRangeException(nameof(inputs), inputs.Count, $"Embedding batch size must be at most {MaxBatchSize}.");
        }

        var normalized = new List<string>(inputs.Count);
        foreach (var input in inputs)
        {
            var value = input?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("Embedding inputs must not be empty.", nameof(inputs));
            }

            if (value.Length > MaxInputLength)
            {
                throw new ArgumentOutOfRangeException(nameof(inputs), value.Length, $"Embedding input must be at most {MaxInputLength} characters.");
            }

            if (value.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
            {
                throw new ArgumentException("Embedding inputs must not contain unsupported control characters.", nameof(inputs));
            }

            normalized.Add(value);
        }

        return normalized;
    }

    private static LocalOnnxEmbeddingOptions NormalizeOptions(EmbeddingRequestOptions options)
    {
        var providerType = (options.ProviderType ?? string.Empty).Trim().ToLowerInvariant();
        if (providerType.Length > 0 && providerType is not (ProviderTypeOnnx or "local" or "local_onnx" or "local-onnx"))
        {
            throw new ArgumentException("Local ONNX embedding client only supports onnx provider type.", nameof(options));
        }

        var modelId = string.IsNullOrWhiteSpace(options.ModelId)
            ? BuiltinOnnxEmbeddingModel.ModelId
            : NormalizeRequiredText(options.ModelId, nameof(options.ModelId), MaxModelIdLength);
        var isBuiltinModel = IsBuiltinModelId(modelId);
        if (BuiltinOnnxEmbeddingModel.IsM3(modelId))
        {
            var directory = Environment.GetEnvironmentVariable("NOVELIST_BGE_M3_DIR");
            var path = !string.IsNullOrWhiteSpace(options.OnnxModelPath) ? options.OnnxModelPath
                : !string.IsNullOrWhiteSpace(directory) ? Path.Combine(directory, "model.onnx")
                : File.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", "bge-m3", "model.onnx"))
                    ? Path.Combine(AppContext.BaseDirectory, "runtime", "bge-m3", "model.onnx")
                    : Path.Combine("build", "runtime", "bge-m3", "model.onnx");
            var graph = NormalizeExistingFile(path, nameof(options.OnnxModelPath));
            var tokenizer = NormalizeExistingFile(string.IsNullOrWhiteSpace(options.OnnxVocabPath)
                ? Path.Combine(Path.GetDirectoryName(graph)!, "tokenizer.json")
                : options.OnnxVocabPath, nameof(options.OnnxVocabPath));
            return new(BuiltinOnnxEmbeddingModel.M3ModelId, graph, tokenizer,
                BuiltinOnnxEmbeddingModel.MaxSequenceLength, BuiltinOnnxEmbeddingModel.M3Dimensions,
                true, BuiltinOnnxEmbeddingModel.PoolingStrategy, NormalizeInputKind(options.InputKind));
        }
        var modelPath = ResolveOnnxModelFile(
            options.OnnxModelPath,
            "model.onnx",
            "NOVELIST_ONNX_MODEL_PATH",
            nameof(options.OnnxModelPath));
        var vocabPath = ResolveOnnxModelFile(
            options.OnnxVocabPath,
            "vocab.txt",
            "NOVELIST_ONNX_VOCAB_PATH",
            nameof(options.OnnxVocabPath));
        var maxSequenceLength = isBuiltinModel
            ? BuiltinOnnxEmbeddingModel.MaxSequenceLength
            : options.MaxSequenceLength ?? DefaultMaxSequenceLength;
        if (maxSequenceLength is <= 2 or > MaxSequenceLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.MaxSequenceLength),
                options.MaxSequenceLength,
                $"Max sequence length must be between 3 and {MaxSequenceLength}.");
        }

        var dimensions = isBuiltinModel
            ? BuiltinOnnxEmbeddingModel.Dimensions
            : options.Dimensions;
        if (dimensions is <= 0 or > MaxDimensions)
        {
            throw new ArgumentOutOfRangeException(nameof(options.Dimensions), dimensions, $"Dimensions must be between 1 and {MaxDimensions}.");
        }

        return new LocalOnnxEmbeddingOptions(
            modelId,
            modelPath,
            vocabPath,
            maxSequenceLength,
            dimensions,
            isBuiltinModel ? BuiltinOnnxEmbeddingModel.NormalizeEmbeddings : options.NormalizeEmbeddings,
            isBuiltinModel ? BuiltinOnnxEmbeddingModel.PoolingStrategy : "mean",
            NormalizeInputKind(options.InputKind));
    }

    private static string PrepareInput(string input, LocalOnnxEmbeddingOptions options)
    {
        return IsBuiltinModelId(options.ModelId) &&
            string.Equals(options.InputKind, BuiltinOnnxEmbeddingModel.QueryInputKind, StringComparison.Ordinal)
                ? BuiltinOnnxEmbeddingModel.QueryInstruction + input
                : input;
    }

    private static bool IsValidOutputShape(LocalOnnxTensorOutput output, int expectedBatchSize, int expectedSequenceLength)
    {
        if (output.BatchSize != expectedBatchSize || output.HiddenSize <= 0)
        {
            return false;
        }

        if (output.IsPooledOutput)
        {
            return output.SequenceLength == 1 &&
                output.Values.Length == output.BatchSize * output.HiddenSize;
        }

        return output.SequenceLength == expectedSequenceLength &&
            output.Values.Length == output.BatchSize * output.SequenceLength * output.HiddenSize;
    }

    private static IReadOnlyList<float> ProjectVector(
        LocalOnnxTensorOutput output,
        IReadOnlyList<long> attentionMask,
        int batch,
        bool normalize,
        string poolingStrategy)
    {
        if (output.IsPooledOutput)
        {
            return CopyPooledVector(output, batch, normalize);
        }

        return string.Equals(poolingStrategy, BuiltinOnnxEmbeddingModel.PoolingStrategy, StringComparison.Ordinal)
            ? ClsPool(output, batch, normalize)
            : MeanPool(output, attentionMask, batch, normalize);
    }

    private static IReadOnlyList<float> CopyPooledVector(
        LocalOnnxTensorOutput output,
        int batch,
        bool normalize)
    {
        var vector = new float[output.HiddenSize];
        Array.Copy(output.Values, batch * output.HiddenSize, vector, 0, output.HiddenSize);
        NormalizeVector(vector, normalize);
        return vector;
    }

    private static IReadOnlyList<float> ClsPool(
        LocalOnnxTensorOutput output,
        int batch,
        bool normalize)
    {
        var vector = new float[output.HiddenSize];
        var offset = batch * output.SequenceLength * output.HiddenSize;
        Array.Copy(output.Values, offset, vector, 0, output.HiddenSize);
        NormalizeVector(vector, normalize);
        return vector;
    }

    private static IReadOnlyList<float> MeanPool(
        LocalOnnxTensorOutput output,
        IReadOnlyList<long> attentionMask,
        int batch,
        bool normalize)
    {
        var vector = new float[output.HiddenSize];
        var tokenCount = 0;
        for (var token = 0; token < output.SequenceLength && token < attentionMask.Count; token++)
        {
            if (attentionMask[token] == 0)
            {
                continue;
            }

            tokenCount++;
            var offset = ((batch * output.SequenceLength) + token) * output.HiddenSize;
            for (var dimension = 0; dimension < output.HiddenSize; dimension++)
            {
                vector[dimension] += output.Values[offset + dimension];
            }
        }

        if (tokenCount == 0)
        {
            throw ProviderError("ONNX embedding attention mask is empty.", retryable: false);
        }

        for (var dimension = 0; dimension < vector.Length; dimension++)
        {
            vector[dimension] /= tokenCount;
        }

        NormalizeVector(vector, normalize);
        return vector;
    }

    private static void NormalizeVector(float[] vector, bool normalize)
    {
        if (normalize)
        {
            var norm = Math.Sqrt(vector.Sum(value => value * value));
            if (norm > 0)
            {
                for (var dimension = 0; dimension < vector.Length; dimension++)
                {
                    vector[dimension] = (float)(vector[dimension] / norm);
                }
            }
        }
    }

    private static string NormalizeExistingFile(string? raw, string name)
    {
        var path = NormalizeLocalPath(raw, name, mustExist: true);
        if (!File.Exists(path))
        {
            throw new ArgumentException($"Local ONNX embedding file was not found: {path}", name);
        }

        return path;
    }

    private static string ResolveOnnxModelFile(
        string? configuredPath,
        string fileName,
        string environmentVariableName,
        string parameterName)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return NormalizeExistingFile(configuredPath, parameterName);
        }

        foreach (var candidate in CandidateBuiltinModelFiles(fileName, environmentVariableName)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw ProviderError(
            $"内置 ONNX embedding 模型文件缺失：{fileName}。请确认发布目录包含 runtime/models/{fileName}（或 runtime/models/{BuiltinOnnxEmbeddingModel.ModelId}/{fileName}），或通过 {environmentVariableName} / NOVELIST_ONNX_MODELS_DIR 指向模型文件。",
            retryable: false);
    }

    private static IEnumerable<string> CandidateBuiltinModelFiles(string fileName, string environmentVariableName)
    {
        var configuredFile = Environment.GetEnvironmentVariable(environmentVariableName);
        if (!string.IsNullOrWhiteSpace(configuredFile))
        {
            yield return Path.GetFullPath(ExpandLocalPath(configuredFile));
        }

        var roots = new List<string>();
        var configuredDirectory = Environment.GetEnvironmentVariable("NOVELIST_ONNX_MODELS_DIR");
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            roots.Add(Path.GetFullPath(ExpandLocalPath(configuredDirectory)));
        }
        else
        {
            roots.AddRange(CandidateBuiltinModelDirectories());
        }
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            yield return Path.Combine(root, fileName);
            foreach (var subdirectory in BuiltinModelSubdirectories(root))
            {
                yield return Path.Combine(subdirectory, fileName);
            }
        }
    }

    // 开发运行与发布包常把模型放进 models/ 下的模型子目录（如 bge-small-zh-v1.5-int8/），
    // 这里按"模型 ID 同名目录 + 以模型 ID 为前缀的目录"两层探测。
    private static IEnumerable<string> BuiltinModelSubdirectories(string root)
    {
        var modelDirectory = Path.Combine(root, BuiltinOnnxEmbeddingModel.ModelId);
        if (Directory.Exists(modelDirectory))
        {
            yield return modelDirectory;
        }

        if (!Directory.Exists(root))
        {
            yield break;
        }

        var prefixed = new List<string>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(directory);
                if (!string.Equals(name, BuiltinOnnxEmbeddingModel.ModelId, StringComparison.OrdinalIgnoreCase) &&
                    name.StartsWith(BuiltinOnnxEmbeddingModel.ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    prefixed.Add(directory);
                }
            }
        }
        catch (IOException)
        {
            // 目录枚举失败不阻断解析，剩余候选继续尝试。
        }
        catch (UnauthorizedAccessException)
        {
        }

        prefixed.Sort(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in prefixed)
        {
            yield return directory;
        }
    }

    private static IEnumerable<string> CandidateBuiltinModelDirectories()
    {
        var baseDirectory = AppContext.BaseDirectory;
        yield return Path.Combine(baseDirectory, "runtime", "models");
        yield return Path.Combine(baseDirectory, "runtime", "onnx", "models", BuiltinOnnxEmbeddingModel.ModelId);
        yield return Path.Combine(baseDirectory, "runtime", "onnx", "models");
        yield return Path.Combine(baseDirectory, "models");

        var currentDirectory = Directory.GetCurrentDirectory();
        yield return Path.Combine(currentDirectory, "build", "runtime", "models");
        yield return Path.Combine(currentDirectory, "build", "runtime", "onnx", "models", BuiltinOnnxEmbeddingModel.ModelId);
        yield return Path.Combine(currentDirectory, "build", "runtime", "onnx", "models");
    }

    private static string NormalizeLocalPath(string? raw, string name, bool mustExist)
    {
        var value = NormalizeRequiredText(raw, name, MaxPathLength);
        var fullPath = Path.GetFullPath(ExpandLocalPath(value));
        if (fullPath.Length > MaxPathLength)
        {
            throw new ArgumentOutOfRangeException(name, fullPath.Length, $"Path must be at most {MaxPathLength} characters.");
        }

        if (mustExist && !File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            throw new ArgumentException($"Local ONNX embedding path was not found: {fullPath}", name);
        }

        return fullPath;
    }

    private static string ExpandLocalPath(string value)
    {
        var expanded = Environment.ExpandEnvironmentVariables(value);
        if (expanded == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (expanded.StartsWith("~/", StringComparison.Ordinal) ||
            expanded.StartsWith(@"~\", StringComparison.Ordinal))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                expanded[2..]);
        }

        return expanded;
    }

    private static string NormalizeRequiredText(string? value, string name, int maxLength)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("Value must be a non-empty string.", name);
        }

        if (normalized.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(name, normalized.Length, $"Value must be at most {maxLength} characters.");
        }

        if (normalized.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
        {
            throw new ArgumentException("Value must not contain unsupported control characters.", name);
        }

        return normalized;
    }

    private static bool IsBuiltinModelId(string modelId)
    {
        return string.Equals(modelId, BuiltinOnnxEmbeddingModel.ModelId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelId, "builtin:" + BuiltinOnnxEmbeddingModel.ModelId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modelId, "Xenova/" + BuiltinOnnxEmbeddingModel.ModelId, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeInputKind(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "" => BuiltinOnnxEmbeddingModel.DocumentInputKind,
            "doc" or "docs" or "document" or "documents" or "index" or "chunk" or "chunks" => BuiltinOnnxEmbeddingModel.DocumentInputKind,
            "query" or "search" => BuiltinOnnxEmbeddingModel.QueryInputKind,
            _ => throw new ArgumentException("Embedding input kind must be document or query.", nameof(value))
        };
    }

    private static BridgeRequestException ProviderError(string message, bool retryable)
    {
        return new BridgeRequestException(
            BridgeErrorCodes.LlmProviderError,
            message,
            retryable: retryable);
    }

    private sealed record LocalOnnxModel(string Key, Func<string, int, BertTokenizedInput> Encode,
        ILocalOnnxEmbeddingRunner Runner) : IDisposable
    {
        public void Dispose() => (Runner as IDisposable)?.Dispose();
    }
}

public sealed record LocalOnnxEmbeddingOptions(
    string ModelId,
    string ModelPath,
    string VocabPath,
    int MaxSequenceLength,
    int? Dimensions,
    bool NormalizeEmbeddings,
    string PoolingStrategy = "mean",
    string InputKind = BuiltinOnnxEmbeddingModel.DocumentInputKind)
{
    public string CacheKey => string.Join(
        "|",
        ModelId,
        ModelPath,
        VocabPath,
        MaxSequenceLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Dimensions?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
        NormalizeEmbeddings ? "1" : "0",
        PoolingStrategy);
}

public interface ILocalOnnxEmbeddingRunnerFactory
{
    ILocalOnnxEmbeddingRunner Create(LocalOnnxEmbeddingOptions options);
}

public interface ILocalOnnxEmbeddingRunner
{
    bool SupportsDynamicSequence => false;

    ValueTask<LocalOnnxTensorOutput> RunAsync(
        LocalOnnxTensorInputs inputs,
        CancellationToken cancellationToken);
}

public sealed record LocalOnnxTensorInputs(
    long[] InputIds,
    long[] AttentionMask,
    long[] TokenTypeIds,
    int BatchSize,
    int SequenceLength)
{
    public static LocalOnnxTensorInputs From(IReadOnlyList<BertTokenizedInput> inputs,
        long? padId = null, bool trimPadding = false)
    {
        if (inputs.Count == 0)
        {
            throw new ArgumentException("At least one tokenized input is required.", nameof(inputs));
        }

        var sequenceLength = inputs.Max(input => input.InputIds.Count);
        if (inputs.Any(input => (padId is null && input.InputIds.Count != sequenceLength) ||
            input.AttentionMask.Count != input.InputIds.Count ||
            input.TokenTypeIds.Count != input.InputIds.Count))
        {
            throw new ArgumentException("Tokenized inputs must have equal sequence lengths.", nameof(inputs));
        }

        if (trimPadding)
        {
            // WordPiece right-pads to 512. Dynamic graphs only need the longest non-padding prefix.
            sequenceLength = inputs.Max(input => input.TokenCount);
        }
        var inputIds = new long[inputs.Count * sequenceLength];
        if (padId.HasValue) Array.Fill(inputIds, padId.Value);
        var attentionMask = new long[inputIds.Length];
        var tokenTypeIds = new long[inputIds.Length];
        for (var batch = 0; batch < inputs.Count; batch++)
        {
            for (var index = 0; index < Math.Min(sequenceLength, inputs[batch].InputIds.Count); index++)
            {
                var offset = batch * sequenceLength + index;
                inputIds[offset] = inputs[batch].InputIds[index];
                attentionMask[offset] = inputs[batch].AttentionMask[index];
                tokenTypeIds[offset] = inputs[batch].TokenTypeIds[index];
            }
        }

        return new LocalOnnxTensorInputs(inputIds, attentionMask, tokenTypeIds, inputs.Count, sequenceLength);
    }
}

public sealed record LocalOnnxTensorOutput(
    float[] Values,
    int BatchSize,
    int SequenceLength,
    int HiddenSize,
    bool IsPooledOutput = false);

public sealed record BertTokenizedInput(
    IReadOnlyList<long> InputIds,
    IReadOnlyList<long> AttentionMask,
    IReadOnlyList<long> TokenTypeIds)
{
    public int TokenCount => AttentionMask.Count(value => value != 0);
}

internal sealed class BgeM3Tokenizer
{
    private readonly SentencePieceTokenizer _tokenizer;

    public BgeM3Tokenizer(string path)
    {
        using var file = File.OpenRead(path);
        _tokenizer = SentencePieceTokenizer.CreateFromTokenizerJson(file, false, false);
    }

    public BertTokenizedInput Encode(string text, int maxLength)
    {
        // tokenizer.json already has XLM-R vocabulary offsets. Reserve both special tokens even on truncation.
        var pieces = _tokenizer.EncodeToIds(text, false, false, maxLength - 2, out _, out _);
        var ids = new long[pieces.Count + 2];
        ids[0] = 0; // <s>
        for (var i = 0; i < pieces.Count; i++) ids[i + 1] = pieces[i];
        ids[^1] = 2; // </s>
        var mask = new long[ids.Length];
        Array.Fill(mask, 1L);
        return new(ids, mask, new long[ids.Length]);
    }
}

public sealed class BertWordPieceTokenizer
{
    private const string UnknownToken = "[UNK]";
    private const string ClsToken = "[CLS]";
    private const string SepToken = "[SEP]";
    private const string PadToken = "[PAD]";
    private const int MaxInputCharsPerWord = 100;

    private readonly IReadOnlyDictionary<string, long> _vocabulary;
    private readonly long _unknownId;
    private readonly long _clsId;
    private readonly long _sepId;
    private readonly long _padId;

    private BertWordPieceTokenizer(IReadOnlyDictionary<string, long> vocabulary)
    {
        _vocabulary = vocabulary;
        _unknownId = RequiredToken(vocabulary, UnknownToken);
        _clsId = RequiredToken(vocabulary, ClsToken);
        _sepId = RequiredToken(vocabulary, SepToken);
        _padId = RequiredToken(vocabulary, PadToken);
    }

    public static BertWordPieceTokenizer Load(string vocabPath)
    {
        var vocabulary = new Dictionary<string, long>(StringComparer.Ordinal);
        var index = 0L;
        foreach (var line in File.ReadLines(vocabPath))
        {
            var token = line.Trim();
            if (token.Length == 0 || vocabulary.ContainsKey(token))
            {
                index++;
                continue;
            }

            vocabulary[token] = index++;
        }

        return new BertWordPieceTokenizer(vocabulary);
    }

    public BertTokenizedInput Encode(string text, int maxSequenceLength)
    {
        if (maxSequenceLength <= 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSequenceLength), maxSequenceLength, "Max sequence length must be greater than 2.");
        }

        var wordPieces = new List<long>();
        foreach (var token in BasicTokenize(text))
        {
            wordPieces.AddRange(WordPieceTokenize(token));
        }

        var available = maxSequenceLength - 2;
        if (wordPieces.Count > available)
        {
            wordPieces.RemoveRange(available, wordPieces.Count - available);
        }

        var inputIds = new List<long>(maxSequenceLength) { _clsId };
        inputIds.AddRange(wordPieces);
        inputIds.Add(_sepId);

        var attentionMask = Enumerable.Repeat(1L, inputIds.Count).ToList();
        var tokenTypeIds = Enumerable.Repeat(0L, inputIds.Count).ToList();
        while (inputIds.Count < maxSequenceLength)
        {
            inputIds.Add(_padId);
            attentionMask.Add(0);
            tokenTypeIds.Add(0);
        }

        return new BertTokenizedInput(inputIds, attentionMask, tokenTypeIds);
    }

    private IEnumerable<string> BasicTokenize(string text)
    {
        var current = new List<char>();
        foreach (var raw in text)
        {
            var value = char.ToLowerInvariant(raw);
            if (char.IsWhiteSpace(value) || char.IsControl(value))
            {
                foreach (var token in FlushCurrent(current))
                {
                    yield return token;
                }

                continue;
            }

            if (IsCjk(value) || IsPunctuation(value))
            {
                foreach (var token in FlushCurrent(current))
                {
                    yield return token;
                }

                yield return value.ToString();
                continue;
            }

            current.Add(value);
        }

        foreach (var token in FlushCurrent(current))
        {
            yield return token;
        }
    }

    private IEnumerable<long> WordPieceTokenize(string token)
    {
        if (token.Length > MaxInputCharsPerWord)
        {
            yield return _unknownId;
            yield break;
        }

        var start = 0;
        var pieces = new List<long>();
        while (start < token.Length)
        {
            var end = token.Length;
            long? current = null;
            while (start < end)
            {
                var candidate = token[start..end];
                if (start > 0)
                {
                    candidate = "##" + candidate;
                }

                if (_vocabulary.TryGetValue(candidate, out var id))
                {
                    current = id;
                    break;
                }

                end--;
            }

            if (current is null)
            {
                yield return _unknownId;
                yield break;
            }

            pieces.Add(current.Value);
            start = end;
        }

        foreach (var piece in pieces)
        {
            yield return piece;
        }
    }

    private static IEnumerable<string> FlushCurrent(List<char> current)
    {
        if (current.Count == 0)
        {
            yield break;
        }

        yield return new string(current.ToArray());
        current.Clear();
    }

    private static bool IsCjk(char value)
    {
        return value is >= '\u4E00' and <= '\u9FFF' or
            >= '\u3400' and <= '\u4DBF' or
            >= '\uF900' and <= '\uFAFF';
    }

    private static bool IsPunctuation(char value)
    {
        return char.IsPunctuation(value) ||
            value is >= '\u3000' and <= '\u303F' or
            >= '\uFF00' and <= '\uFFEF';
    }

    private static long RequiredToken(IReadOnlyDictionary<string, long> vocabulary, string token)
    {
        return vocabulary.TryGetValue(token, out var value)
            ? value
            : throw new ArgumentException($"ONNX vocab is missing required token {token}.");
    }
}

internal sealed class LocalOnnxEmbeddingRunnerFactory : ILocalOnnxEmbeddingRunnerFactory
{
    public ILocalOnnxEmbeddingRunner Create(LocalOnnxEmbeddingOptions options)
    {
        return new LocalOnnxEmbeddingRunner(options);
    }
}

internal sealed class LocalOnnxEmbeddingRunner : ILocalOnnxEmbeddingRunner, IDisposable
{
    public bool SupportsDynamicSequence { get; }
    private readonly InferenceSession _session;
    private readonly string[]? _denseOutputs;
    private readonly LocalOnnxSessionInputNames _inputNames;
    private readonly object _sync = new();

    public LocalOnnxEmbeddingRunner(LocalOnnxEmbeddingOptions options)
    {
        try
        {
            _session = new InferenceSession(options.ModelPath);
            try
            {
                _inputNames = LocalOnnxSessionInputNames.From(ReadSessionInputNames(_session));
                SupportsDynamicSequence = _session.InputMetadata.Values.All(input =>
                    input.Dimensions is [_, < 0]);
                if (BuiltinOnnxEmbeddingModel.IsM3(options.ModelId))
                {
                    var name = new[] { "dense_vecs", "sentence_embedding", "token_embeddings", "last_hidden_state" }
                        .FirstOrDefault(_session.OutputMetadata.ContainsKey);
                    _denseOutputs = [name ?? throw ProviderError("BGE-M3 模型缺少稠密向量输出。", retryable: false)];
                }
            }
            catch
            {
                _session.Dispose();
                throw;
            }
        }
        catch (BridgeRequestException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw ProviderError($"ONNX Runtime 初始化失败: {SanitizeRuntimeError(ex)}", retryable: false);
        }
    }

    public ValueTask<LocalOnnxTensorOutput> RunAsync(
        LocalOnnxTensorInputs inputs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestItems = new List<NamedOnnxValue>(3)
            {
                CreateInput(_inputNames.InputIdsName, inputs.InputIds, inputs.BatchSize, inputs.SequenceLength)
            };
            if (_inputNames.AttentionMaskName is not null)
            {
                requestItems.Add(CreateInput(_inputNames.AttentionMaskName, inputs.AttentionMask, inputs.BatchSize, inputs.SequenceLength));
            }

            if (_inputNames.TokenTypeIdsName is not null)
            {
                requestItems.Add(CreateInput(_inputNames.TokenTypeIdsName, inputs.TokenTypeIds, inputs.BatchSize, inputs.SequenceLength));
            }

            try
            {
                using var run = new RunOptions();
                using var registration = cancellationToken.Register(static state => ((RunOptions)state!).Terminate = true, run);
                using var results = _session.Run(requestItems, _denseOutputs ?? _session.OutputNames, run);
                var output = ExtractOutput(results);
                var values = ExtractFloatValues(output.Tensor);
                var shape = ExtractTensorDimensions(output.Tensor);
                return ValueTask.FromResult(CreateTensorOutput(output.Name, values, shape, inputs));
            }
            catch (BridgeRequestException)
            {
                throw;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw ProviderError($"ONNX inference failed: {SanitizeRuntimeError(ex)}", retryable: false);
            }
        }
    }

    public void Dispose()
    {
        _session.Dispose();
    }

    private static NamedOnnxValue CreateInput(string name, long[] values, int batchSize, int sequenceLength)
    {
        var dimensions = new[] { batchSize, sequenceLength };
        var tensor = new DenseTensor<long>(values.AsMemory(), dimensions);
        return NamedOnnxValue.CreateFromTensor(name, tensor);
    }

    private static string SanitizeRuntimeError(Exception exception)
    {
        var message = exception.Message.Trim();
        return string.IsNullOrWhiteSpace(message)
            ? exception.GetType().Name
            : message;
    }

    private static LocalOnnxNamedTensorOutput ExtractOutput(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
    {
        var outputs = new List<LocalOnnxNamedTensorOutput>();
        foreach (var item in results)
        {
            if (item.Value is Tensor<float> tensor)
            {
                outputs.Add(new LocalOnnxNamedTensorOutput(item.Name ?? string.Empty, tensor));
            }
        }

        if (outputs.Count == 0)
        {
            throw ProviderError("ONNX inference returned no outputs.", retryable: false);
        }

        return outputs.FirstOrDefault(item => IsPooledOutputName(item.Name)) ??
            outputs.FirstOrDefault(item => string.Equals(item.Name, "last_hidden_state", StringComparison.Ordinal)) ??
            outputs[0];
    }

    private static float[] ExtractFloatValues(Tensor<float> tensor)
    {
        return tensor.ToArray();
    }

    private static IReadOnlyList<int> ExtractTensorDimensions(Tensor<float> tensor)
    {
        return tensor.Dimensions.ToArray();
    }

    private static LocalOnnxTensorOutput CreateTensorOutput(
        string outputName,
        float[] values,
        IReadOnlyList<int> shape,
        LocalOnnxTensorInputs inputs)
    {
        if (shape.Count == 3)
        {
            ValidateDimension(shape[0], inputs.BatchSize, "batch");
            ValidateDimension(shape[1], inputs.SequenceLength, "sequence");
            ValidatePositiveDimension(shape[2], "hidden");
            var hiddenSize = shape[2];
            if (values.LongLength != (long)inputs.BatchSize * inputs.SequenceLength * hiddenSize)
            {
                throw ProviderError("ONNX last_hidden_state shape is not compatible with embedding inputs.", retryable: false);
            }

            return new LocalOnnxTensorOutput(values, inputs.BatchSize, inputs.SequenceLength, hiddenSize);
        }

        if (shape.Count == 2)
        {
            ValidateDimension(shape[0], inputs.BatchSize, "batch");
            ValidatePositiveDimension(shape[1], "hidden");
            var hiddenSize = shape[1];
            if (values.LongLength != (long)inputs.BatchSize * hiddenSize)
            {
                throw ProviderError("ONNX pooled embedding shape is not compatible with embedding inputs.", retryable: false);
            }

            return new LocalOnnxTensorOutput(values, inputs.BatchSize, 1, hiddenSize, IsPooledOutput: true);
        }

        if (shape.Count == 1 && inputs.BatchSize == 1)
        {
            ValidatePositiveDimension(shape[0], "hidden");
            if (values.LongLength != shape[0])
            {
                throw ProviderError("ONNX single embedding shape is not compatible with embedding inputs.", retryable: false);
            }

            return new LocalOnnxTensorOutput(values, inputs.BatchSize, 1, shape[0], IsPooledOutput: true);
        }

        if (IsPooledOutputName(outputName) && values.LongLength % inputs.BatchSize == 0)
        {
            var hiddenSize = checked((int)(values.LongLength / inputs.BatchSize));
            return new LocalOnnxTensorOutput(values, inputs.BatchSize, 1, hiddenSize, IsPooledOutput: true);
        }

        var sequenceVectorLength = (long)inputs.BatchSize * inputs.SequenceLength;
        if (values.LongLength % sequenceVectorLength == 0)
        {
            var hiddenSize = checked((int)(values.LongLength / sequenceVectorLength));
            return new LocalOnnxTensorOutput(values, inputs.BatchSize, inputs.SequenceLength, hiddenSize);
        }

        if (values.LongLength % inputs.BatchSize == 0)
        {
            var hiddenSize = checked((int)(values.LongLength / inputs.BatchSize));
            return new LocalOnnxTensorOutput(values, inputs.BatchSize, 1, hiddenSize, IsPooledOutput: true);
        }

        throw ProviderError("ONNX output shape is not compatible with embedding inputs.", retryable: false);
    }

    private static void ValidateDimension(int actual, int expected, string name)
    {
        if (actual != expected)
        {
            throw ProviderError($"ONNX output {name} dimension mismatch: expected {expected}, got {actual}.", retryable: false);
        }
    }

    private static void ValidatePositiveDimension(int value, string name)
    {
        if (value <= 0)
        {
            throw ProviderError($"ONNX output {name} dimension must be positive.", retryable: false);
        }
    }

    private static bool IsPooledOutputName(string outputName)
    {
        var normalized = NormalizeName(outputName);
        return normalized is "sentence_embedding" or "sentenceembedding" or "pooler_output" or
            "pooleroutput" or "pooled_output" or "pooledoutput" or "embedding" or "embeddings" ||
            normalized.Contains("sentence", StringComparison.Ordinal) ||
            normalized.Contains("pooler", StringComparison.Ordinal) ||
            normalized.Contains("pooled", StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> ReadSessionInputNames(InferenceSession session)
    {
        return session.InputMetadata.Keys
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToArray();
    }

    private static string NormalizeName(string value)
    {
        return value.Trim().ToLowerInvariant()
            .Replace('-', '_')
            .Replace('.', '_')
            .Replace(':', '_');
    }

    private static BridgeRequestException ProviderError(string message, bool retryable)
    {
        return new BridgeRequestException(
            BridgeErrorCodes.LlmProviderError,
            message,
            retryable: retryable);
    }

    private sealed record LocalOnnxNamedTensorOutput(string Name, Tensor<float> Tensor);

    private sealed record LocalOnnxSessionInputNames(
        string InputIdsName,
        string? AttentionMaskName,
        string? TokenTypeIdsName)
    {
        public static LocalOnnxSessionInputNames From(IReadOnlyList<string> inputNames)
        {
            if (inputNames.Count == 0)
            {
                return new LocalOnnxSessionInputNames("input_ids", "attention_mask", "token_type_ids");
            }

            var inputIds = inputNames.FirstOrDefault(IsInputIdsName);
            var attentionMask = inputNames.FirstOrDefault(IsAttentionMaskName);
            var tokenTypeIds = inputNames.FirstOrDefault(IsTokenTypeIdsName);
            if (inputIds is null && inputNames.Count == 1)
            {
                inputIds = inputNames[0];
            }

            if (inputIds is null)
            {
                throw ProviderError(
                    "ONNX model input schema is not supported. Expected an input_ids tensor.",
                    retryable: false);
            }

            var recognized = new HashSet<string>(StringComparer.Ordinal)
            {
                inputIds
            };
            if (attentionMask is not null)
            {
                recognized.Add(attentionMask);
            }

            if (tokenTypeIds is not null)
            {
                recognized.Add(tokenTypeIds);
            }

            var unsupported = inputNames.Where(name => !recognized.Contains(name)).ToArray();
            if (unsupported.Length > 0)
            {
                throw ProviderError(
                    "ONNX model has unsupported required input tensors: " + string.Join(", ", unsupported),
                    retryable: false);
            }

            return new LocalOnnxSessionInputNames(inputIds, attentionMask, tokenTypeIds);
        }

        private static bool IsInputIdsName(string name)
        {
            var normalized = NormalizeName(name);
            return normalized.Contains("input_ids", StringComparison.Ordinal) ||
                normalized.Contains("inputids", StringComparison.Ordinal) ||
                (normalized.Contains("input", StringComparison.Ordinal) &&
                    normalized.Contains("id", StringComparison.Ordinal));
        }

        private static bool IsAttentionMaskName(string name)
        {
            var normalized = NormalizeName(name);
            return normalized.Contains("attention_mask", StringComparison.Ordinal) ||
                normalized.Contains("attentionmask", StringComparison.Ordinal) ||
                normalized.Contains("mask", StringComparison.Ordinal);
        }

        private static bool IsTokenTypeIdsName(string name)
        {
            var normalized = NormalizeName(name);
            return normalized.Contains("token_type_ids", StringComparison.Ordinal) ||
                normalized.Contains("tokentypeids", StringComparison.Ordinal) ||
                normalized.Contains("segment_ids", StringComparison.Ordinal) ||
                normalized.Contains("segmentids", StringComparison.Ordinal);
        }
    }
}
