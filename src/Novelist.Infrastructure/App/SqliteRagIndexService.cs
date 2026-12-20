using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Infrastructure.App;

public sealed class SqliteRagIndexService : IRagIndexService, IRagSemanticSearchService, IRagIndexRefreshNotifier
{
    private const string ChunkerVersion = "paragraph-v1";
    private const int MaxChunkChars = 1800;
    private const int LocalChunkChars = 480;
    private const string LocalChunkerVersion = "paragraph-bge-480-v2";
    private const int EmbeddingBatchSize = 64;
    private static readonly Regex BlankLinePattern = new(@"\n\s*\n", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly AppInitializationOptions _options;
    private readonly INovelService _novels;
    private readonly IChapterContentService _chapters;
    private readonly IEmbeddingConfigurationService _embeddingConfiguration;
    private readonly IEmbeddingClient _embeddings;
    private readonly ISqliteVecTableProvisioner _vecProvisioner;
    private readonly ISqliteVecQueryProvider _vecQuery;
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ConcurrentDictionary<long, byte> _rebuilding = new();

    public SqliteRagIndexService(
        AppInitializationOptions? options = null,
        INovelService? novels = null,
        IChapterContentService? chapters = null,
        IEmbeddingConfigurationService? embeddingConfiguration = null,
        IEmbeddingClient? embeddings = null,
        ISqliteVecTableProvisioner? vecProvisioner = null,
        ISqliteVecQueryProvider? vecQuery = null)
    {
        _options = options ?? new AppInitializationOptions();
        _novels = novels ?? new FileSystemNovelService(_options);
        _chapters = chapters ?? new FileSystemChapterContentService(_options, _novels);
        _embeddingConfiguration = embeddingConfiguration ?? new NullEmbeddingConfigurationService();
        _embeddings = embeddings ?? new HybridEmbeddingClient();
        var defaultVec = vecProvisioner as SqliteVecTableProvisioner ?? new SqliteVecTableProvisioner();
        _vecProvisioner = vecProvisioner ?? defaultVec;
        _vecQuery = vecQuery ?? (vecProvisioner as ISqliteVecQueryProvider) ?? defaultVec;
    }

    public async ValueTask<RagIndexStatePayload?> GetIndexStateAsync(
        long novelId,
        CancellationToken cancellationToken)
    {
        ValidateNovelId(novelId);
        var options = await _embeddingConfiguration.GetActiveEmbeddingOptionsAsync(cancellationToken);
        return await ReadIndexStateAsync(novelId, options, cancellationToken);
    }

    private async ValueTask<RagIndexStatePayload?> ReadIndexStateAsync(long novelId, EmbeddingRequestOptions? options,
        CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var databasePath = await DatabasePathAsync(cancellationToken);
            await EnsureSchemaAsync(databasePath, cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT novel_id, provider_key, model_id, dimensions, chunker_version, status,
                       chunk_count, vector_table, last_error, updated_at,
                       (SELECT profile_hash FROM rag_embedding_profiles WHERE novel_id = $novel_id)
                FROM rag_index_state
                WHERE novel_id = $novel_id;
                """;
            command.Parameters.AddWithValue("$novel_id", novelId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            var state = ReadState(reader);
            if (state.Status == "building")
                return state with { Status = "stale", LastError = "上次索引重建中断，请重新建立索引。" };
            if (state.Status != "ready") return state;
            if (options is null)
                return state with { Status = "missing_config", LastError = "请配置本地或在线向量模型。" };
            if (!string.Equals(options.ProviderKey, state.ProviderKey, StringComparison.OrdinalIgnoreCase) ||
                options.ModelId != state.ModelId || (options.Dimensions is int width && state.Dimensions != width) ||
                state.ChunkerVersion != (SqliteVecSearchRecord.IsLocalBge(options) ? LocalChunkerVersion : ChunkerVersion) ||
                (!reader.IsDBNull(10) && reader.GetString(10) != ProfileHash(options)))
                return state with { Status = "stale", LastError = "向量配置已变化，请重建当前作品索引。" };
            return state;
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async ValueTask<IReadOnlyList<RagChunkPayload>> GetIndexedChunksAsync(
        long novelId,
        CancellationToken cancellationToken)
    {
        ValidateNovelId(novelId);
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var databasePath = await DatabasePathAsync(cancellationToken);
            await EnsureSchemaAsync(databasePath, cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT chunk_id, novel_id, chapter_number, chunk_type, chunk_index, start_position,
                       content, content_hash, file_path, title
                FROM rag_chunks
                WHERE novel_id = $novel_id
                ORDER BY chapter_number ASC, chunk_index ASC;
                """;
            command.Parameters.AddWithValue("$novel_id", novelId);
            var chunks = new List<RagChunkPayload>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                chunks.Add(ReadChunk(reader));
            }

            return chunks;
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async ValueTask<RagIndexStatePayload> RebuildNovelAsync(long novelId, CancellationToken cancellationToken)
    {
        ValidateNovelId(novelId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_rebuilding.TryAdd(novelId, 0))
            throw new InvalidOperationException("当前作品正在重建检索索引。");
        try
        {
            return await RebuildCoreAsync(novelId, cancellationToken);
        }
        finally
        {
            _rebuilding.TryRemove(novelId, out _);
        }
    }

    private async ValueTask<RagIndexStatePayload> RebuildCoreAsync(long novelId, CancellationToken cancellationToken)
    {
        var database = await DatabasePathAsync(cancellationToken);
        await EnsureNovelExistsAsync(novelId, cancellationToken);
        var options = await _embeddingConfiguration.GetActiveEmbeddingOptionsAsync(cancellationToken);
        var local = options is not null && SqliteVecSearchRecord.IsLocalBge(options);
        var chunkLimit = local ? LocalChunkChars : MaxChunkChars;
        var chunks = await BuildChunksAsync(novelId, chunkLimit, cancellationToken);
        var state = new RagIndexStatePayload(novelId, options?.ProviderKey ?? "", options?.ModelId ?? "",
            options?.Dimensions ?? 0, local ? LocalChunkerVersion : ChunkerVersion, "ready", chunks.Count,
            "", "", DateTimeOffset.UtcNow);
        if (options is null)
        {
            state = state with { Status = "missing_config", LastError = "Embedding provider is not configured." };
            if (await GetIndexStateAsync(novelId, cancellationToken) is null)
                await ReplaceChunksAndStateAsync(database, chunks, state, null, null, cancellationToken);
            return state;
        }

        var profile = ProfileHash(options);
        try
        {
            IReadOnlyList<EmbeddingItemResult> items = chunks.Count == 0 ? [] :
                await EmbedChunksAsync(chunks, options, cancellationToken);
            if (items.Count > 0)
            {
                var width = items[0].Vector.Count;
                state = state with { Dimensions = width, VectorTable = SqliteVecTableProvisioner.BuildVectorTableName(novelId, width) };
            }

            await _refreshGate.WaitAsync(cancellationToken);
            try
            {
                var currentChunks = await BuildChunksAsync(novelId, chunkLimit, cancellationToken);
                if (!await MatchesSourceAsync(database, profile, cancellationToken))
                    return state with { Status = "stale", LastError = "数据目录或向量配置已变化，请重新建立索引。" };
                if (!ChunksMatch(chunks, currentChunks))
                {
                    var stale = BuildContentChangedDuringRebuildState(novelId, options, currentChunks);
                    await ReplaceChunksAndStateAsync(database, currentChunks, stale, null, null, cancellationToken);
                    return stale;
                }

                state = state with { UpdatedAt = DateTimeOffset.UtcNow };
                await ReplaceChunksAndStateAsync(database, chunks, state, items, profile, cancellationToken);
                return state;
            }
            finally
            {
                _refreshGate.Release();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // A failed replacement must never discard a previously usable generation.
            var failed = state with { Status = "failed", VectorTable = "", LastError = ex.Message, UpdatedAt = DateTimeOffset.UtcNow };
            if (await DatabasePathAsync(CancellationToken.None) == database &&
                await GetIndexStateAsync(novelId, CancellationToken.None) is null)
                await ReplaceChunksAndStateAsync(database, chunks, failed, null, null, CancellationToken.None);
            if (ex is BridgeRequestException) throw;
            return failed;
        }
    }

    private async ValueTask<bool> MatchesSourceAsync(string database, string profile, CancellationToken cancellationToken)
    {
        var active = await _embeddingConfiguration.GetActiveEmbeddingOptionsAsync(cancellationToken);
        return active is not null && ProfileHash(active) == profile && await DatabasePathAsync(cancellationToken) == database;
    }

    private static string ProfileHash(EmbeddingRequestOptions options)
    {
        // Do not store API credentials, endpoints or local model paths in the index.
        var local = SqliteVecSearchRecord.IsLocalBge(options);
        var model = options.OnnxModelPath;
        var vocabulary = options.OnnxVocabPath;
        if (local && string.IsNullOrWhiteSpace(model))
        {
            if (BuiltinOnnxEmbeddingModel.IsM3(options.ModelId))
                model = Environment.GetEnvironmentVariable("NOVELIST_BGE_M3_DIR") ?? "";
            else
            {
                model = Environment.GetEnvironmentVariable("NOVELIST_ONNX_MODEL_PATH") ??
                    Environment.GetEnvironmentVariable("NOVELIST_ONNX_MODELS_DIR") ?? "";
                if (string.IsNullOrWhiteSpace(vocabulary))
                    vocabulary = Environment.GetEnvironmentVariable("NOVELIST_ONNX_VOCAB_PATH") ?? "";
            }
        }
        return HashContent(string.Join("\n", options.ProviderType, options.ProviderKey.ToLowerInvariant(),
            HashContent(options.EndpointUrl), HashContent(options.ModelId), HashContent(model), HashContent(vocabulary),
            options.Dimensions?.ToString(CultureInfo.InvariantCulture), options.MaxSequenceLength?.ToString(CultureInfo.InvariantCulture),
            options.NormalizeEmbeddings ? "1" : "0"));
    }

    public async ValueTask<IReadOnlyList<RagSearchHitPayload>> SearchAsync(
        long novelId,
        string query,
        int topK,
        CancellationToken cancellationToken)
    {
        ValidateNovelId(novelId);
        if (topK <= 0)
        {
            return [];
        }

        var normalizedQuery = (query ?? string.Empty).Trim();
        if (normalizedQuery.Length == 0)
        {
            return [];
        }

        var databasePath = await DatabasePathAsync(cancellationToken);
        var embeddingOptions = await _embeddingConfiguration.GetActiveEmbeddingOptionsAsync(cancellationToken);
        var state = await ReadIndexStateAsync(novelId, embeddingOptions, cancellationToken);
        if (state is null ||
            embeddingOptions is null ||
            state.Status != "ready" ||
            state.Dimensions <= 0 ||
            string.IsNullOrWhiteSpace(state.VectorTable))
        {
            return [];
        }

        var profile = ProfileHash(embeddingOptions);
        var queryEmbedding = await _embeddings.EmbedAsync(
            [normalizedQuery],
            embeddingOptions with
            {
                Dimensions = state.Dimensions,
                InputKind = BuiltinOnnxEmbeddingModel.QueryInputKind
            },
            cancellationToken);
        if (queryEmbedding.Dimensions != state.Dimensions ||
            queryEmbedding.Items.Count != 1 ||
            queryEmbedding.Items[0].Vector.Count != state.Dimensions)
        {
            return [];
        }

        if (!await MatchesSourceAsync(databasePath, profile, cancellationToken)) return [];
        var vectorResults = await _vecQuery.SearchAsync(
            databasePath,
            new SqliteVecSearchRequest(
                state.VectorTable,
                state.Dimensions,
                queryEmbedding.Items[0].Vector,
                Math.Min(topK, 40)),
            cancellationToken);
        if (vectorResults.Count == 0)
        {
            return [];
        }

        var chunks = await GetChunksByRowIdAsync(
            novelId,
            vectorResults.Select(item => item.RowId).ToArray(),
            cancellationToken);
        // Rowids may be recycled by a concurrent rebuild while the query vector is being computed.
        if (await GetIndexStateAsync(novelId, cancellationToken) != state ||
            await DatabasePathAsync(cancellationToken) != databasePath) return [];
        var hits = new List<RagSearchHitPayload>(vectorResults.Count);
        foreach (var result in vectorResults.OrderBy(item => item.Distance).ThenBy(item => item.RowId))
        {
            if (!chunks.TryGetValue(result.RowId, out var chunk))
            {
                continue;
            }

            hits.Add(new RagSearchHitPayload(
                chunk.ChunkId,
                chunk.NovelId,
                chunk.ChapterNumber,
                chunk.ChunkType,
                chunk.ChunkIndex,
                chunk.StartPosition,
                chunk.Content,
                chunk.FilePath,
                chunk.Title,
                result.Distance,
                result.Relevance(embeddingOptions)));
        }

        return hits;
    }

    public async ValueTask MarkNovelIndexStaleAsync(
        long novelId,
        string reason,
        CancellationToken cancellationToken)
    {
        ValidateNovelId(novelId);
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            var state = await ReadIndexStateAsync(novelId, null, cancellationToken);
            if (state is null)
            {
                return;
            }

            await UpsertStateAsync(state with
            {
                Status = "stale",
                LastError = string.IsNullOrWhiteSpace(reason) ? "Index content changed." : reason.Trim(),
                UpdatedAt = DateTimeOffset.UtcNow
            }, cancellationToken);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async ValueTask<IReadOnlyList<EmbeddingItemResult>> EmbedChunksAsync(
        IReadOnlyList<RagChunkPayload> chunks,
        EmbeddingRequestOptions options,
        CancellationToken cancellationToken)
    {
        var results = new List<EmbeddingItemResult>(chunks.Count);
        for (var offset = 0; offset < chunks.Count; offset += EmbeddingBatchSize)
        {
            var batch = chunks
                .Skip(offset)
                .Take(EmbeddingBatchSize)
                .Select(chunk => chunk.Content)
                .ToArray();
            var response = await _embeddings.EmbedAsync(batch, options, cancellationToken);
            if (response.Items.Count != batch.Length)
            {
                throw new InvalidOperationException("Embedding response count does not match the requested batch.");
            }

            if (response.Dimensions <= 0 ||
                (options.Dimensions is int expected && expected != response.Dimensions) ||
                (results.Count > 0 && response.Dimensions != results[0].Vector.Count))
            {
                throw new InvalidOperationException("Embedding dimensions changed during a rebuild.");
            }

            foreach (var item in response.Items.OrderBy(item => item.Index))
            {
                if (item.Index != results.Count - offset || item.Vector.Count != response.Dimensions ||
                    item.Vector.Any(value => !float.IsFinite(value)))
                    throw new InvalidOperationException("向量批次的序号、维度或数值无效。");
                results.Add(item with { Index = results.Count });
            }
        }

        return results;
    }

    private async ValueTask<Dictionary<long, RagChunkPayload>> GetChunksByRowIdAsync(
        long novelId,
        IReadOnlyList<long> rowIds,
        CancellationToken cancellationToken)
    {
        if (rowIds.Count == 0)
        {
            return [];
        }

        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var databasePath = await DatabasePathAsync(cancellationToken);
            await EnsureSchemaAsync(databasePath, cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            var result = new Dictionary<long, RagChunkPayload>();
            foreach (var rowId in rowIds.Distinct())
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT rowid, chunk_id, novel_id, chapter_number, chunk_type, chunk_index, start_position,
                           content, content_hash, file_path, title
                    FROM rag_chunks
                    WHERE novel_id = $novel_id AND rowid = $rowid;
                    """;
                command.Parameters.AddWithValue("$novel_id", novelId);
                command.Parameters.AddWithValue("$rowid", rowId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    result[rowId] = new RagChunkPayload(
                        reader.GetString(1),
                        reader.GetInt64(2),
                        reader.GetInt32(3),
                        reader.GetString(4),
                        reader.GetInt32(5),
                        reader.GetInt32(6),
                        reader.GetString(7),
                        reader.GetString(8),
                        reader.GetString(9),
                        reader.GetString(10));
                }
            }

            return result;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private static RagIndexStatePayload BuildContentChangedDuringRebuildState(
        long novelId,
        EmbeddingRequestOptions embeddingOptions,
        IReadOnlyList<RagChunkPayload> currentChunks)
    {
        return new RagIndexStatePayload(
            novelId,
            embeddingOptions.ProviderKey,
            embeddingOptions.ModelId,
            embeddingOptions.Dimensions ?? 0,
            SqliteVecSearchRecord.IsLocalBge(embeddingOptions) ? LocalChunkerVersion : ChunkerVersion,
            Status: "stale",
            ChunkCount: currentChunks.Count,
            VectorTable: string.Empty,
            LastError: "Index content changed during rebuild; rebuild again.",
            UpdatedAt: DateTimeOffset.UtcNow);
    }

    private static bool ChunksMatch(
        IReadOnlyList<RagChunkPayload> left,
        IReadOnlyList<RagChunkPayload> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            var leftChunk = left[index];
            var rightChunk = right[index];
            if (!string.Equals(leftChunk.ChunkId, rightChunk.ChunkId, StringComparison.Ordinal) ||
                !string.Equals(leftChunk.Title, rightChunk.Title, StringComparison.Ordinal) ||
                !string.Equals(leftChunk.ContentHash, rightChunk.ContentHash, StringComparison.Ordinal) ||
                !string.Equals(leftChunk.FilePath, rightChunk.FilePath, StringComparison.Ordinal) ||
                leftChunk.ChapterNumber != rightChunk.ChapterNumber ||
                leftChunk.ChunkIndex != rightChunk.ChunkIndex ||
                leftChunk.StartPosition != rightChunk.StartPosition)
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask<IReadOnlyList<RagChunkPayload>> BuildChunksAsync(
        long novelId,
        int chunkLimit,
        CancellationToken cancellationToken)
    {
        var chapters = await _chapters.GetChaptersAsync(novelId, cancellationToken);
        var chunks = new List<RagChunkPayload>();
        var chunkIndex = 0;
        foreach (var chapter in chapters.OrderBy(item => item.ChapterNumber))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = await _chapters.GetContentAsync(novelId, chapter.FilePath, cancellationToken);
            foreach (var segment in SplitContent(content, chunkLimit))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hash = HashContent(segment.Text);
                var chunkId = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{novelId}:{chapter.ChapterNumber}:{chunkIndex}:{hash[..16]}");
                chunks.Add(new RagChunkPayload(
                    chunkId,
                    novelId,
                    chapter.ChapterNumber,
                    "content",
                    chunkIndex,
                    segment.StartPosition,
                    segment.Text,
                    hash,
                    chapter.FilePath,
                    chapter.Title));
                chunkIndex++;
            }
        }

        return chunks;
    }

    private static IEnumerable<TextSegment> SplitContent(string content, int chunkLimit)
    {
        var normalized = (content ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);
        var searchStart = 0;
        var runeOffset = 0;
        foreach (var raw in BlankLinePattern.Split(normalized))
        {
            var paragraph = raw.Trim();
            if (paragraph.Length == 0)
            {
                continue;
            }

            var start = normalized.IndexOf(paragraph, searchStart, StringComparison.Ordinal);
            if (start < 0)
            {
                start = searchStart;
            }

            runeOffset += RuneCount(normalized.AsSpan(searchStart, start - searchStart));
            foreach (var segment in SplitLongParagraph(paragraph, runeOffset, chunkLimit))
            {
                yield return segment;
            }

            searchStart = Math.Min(normalized.Length, start + paragraph.Length);
            runeOffset += RuneCount(paragraph);
        }
    }

    private static IEnumerable<TextSegment> SplitLongParagraph(string paragraph, int baseRunePosition, int chunkLimit)
    {
        var runes = paragraph.EnumerateRunes().ToArray();
        for (var index = 0; index < runes.Length; index += chunkLimit)
        {
            var count = Math.Min(chunkLimit, runes.Length - index);
            yield return new TextSegment(
                RunesToString(runes, index, count),
                baseRunePosition + index);
        }
    }

    private async ValueTask ReplaceChunksAndStateAsync(
        string databasePath,
        IReadOnlyList<RagChunkPayload> chunks,
        RagIndexStatePayload state,
        IReadOnlyList<EmbeddingItemResult>? embeddings,
        string? profile,
        CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            await EnsureSchemaAsync(databasePath, cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM rag_chunks WHERE novel_id = $novel_id;";
                delete.Parameters.AddWithValue("$novel_id", state.NovelId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            var rowIds = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var chunk in chunks)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO rag_chunks
                      (chunk_id, novel_id, chapter_number, chunk_type, chunk_index, start_position,
                       content, content_hash, file_path, title)
                    VALUES
                      ($chunk_id, $novel_id, $chapter_number, $chunk_type, $chunk_index, $start_position,
                       $content, $content_hash, $file_path, $title)
                    RETURNING rowid;
                    """;
                AddChunkParameters(insert, chunk);
                var rowId = (long)(await insert.ExecuteScalarAsync(cancellationToken)
                    ?? throw new InvalidOperationException("SQLite did not return a rowid for the indexed chunk."));
                rowIds[chunk.ChunkId] = rowId;
            }

            if (embeddings is { Count: > 0 })
            {
                var records = embeddings.Select((item, i) =>
                    new SqliteVecVectorRecord(rowIds[chunks[i].ChunkId], chunks[i].ChunkId, item.Vector)).ToArray();
                var request = new SqliteVecProvisionRequest(state.VectorTable, state.Dimensions,
                    SqliteVecTableProvisioner.BuildCreateTableSql(state.VectorTable, state.Dimensions), records);
                if (_vecProvisioner is SqliteVecTableProvisioner sqlite)
                    await sqlite.ProvisionInTransactionAsync(connection, transaction, request, cancellationToken);
                else
                    await _vecProvisioner.ProvisionAsync(databasePath, request, cancellationToken);
            }
            if (profile is not null)
            {
                if (!await MatchesSourceAsync(databasePath, profile, cancellationToken))
                    throw new InvalidOperationException("向量配置或工作区已变化，请重新建立索引。");
                await using var saveProfile = connection.CreateCommand();
                saveProfile.Transaction = transaction;
                saveProfile.CommandText = "INSERT OR REPLACE INTO rag_embedding_profiles(novel_id, profile_hash) VALUES ($novel, $profile);";
                saveProfile.Parameters.AddWithValue("$novel", state.NovelId);
                saveProfile.Parameters.AddWithValue("$profile", profile);
                await saveProfile.ExecuteNonQueryAsync(cancellationToken);
            }
            await UpsertStateAsync(connection, transaction, state, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async ValueTask UpsertStateAsync(
        RagIndexStatePayload state,
        CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var databasePath = await DatabasePathAsync(cancellationToken);
            await EnsureSchemaAsync(databasePath, cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await UpsertStateAsync(connection, transaction, state, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _mutex.Release();
        }
    }

    private static async ValueTask UpsertStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RagIndexStatePayload state,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO rag_index_state
              (novel_id, provider_key, model_id, dimensions, chunker_version, status,
               chunk_count, vector_table, last_error, updated_at)
            VALUES
              ($novel_id, $provider_key, $model_id, $dimensions, $chunker_version, $status,
               $chunk_count, $vector_table, $last_error, $updated_at)
            ON CONFLICT(novel_id) DO UPDATE SET
              provider_key = excluded.provider_key,
              model_id = excluded.model_id,
              dimensions = excluded.dimensions,
              chunker_version = excluded.chunker_version,
              status = excluded.status,
              chunk_count = excluded.chunk_count,
              vector_table = excluded.vector_table,
              last_error = excluded.last_error,
              updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$novel_id", state.NovelId);
        command.Parameters.AddWithValue("$provider_key", state.ProviderKey);
        command.Parameters.AddWithValue("$model_id", state.ModelId);
        command.Parameters.AddWithValue("$dimensions", state.Dimensions);
        command.Parameters.AddWithValue("$chunker_version", state.ChunkerVersion);
        command.Parameters.AddWithValue("$status", state.Status);
        command.Parameters.AddWithValue("$chunk_count", state.ChunkCount);
        command.Parameters.AddWithValue("$vector_table", state.VectorTable);
        command.Parameters.AddWithValue("$last_error", state.LastError);
        command.Parameters.AddWithValue("$updated_at", state.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async ValueTask EnsureSchemaAsync(string databasePath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS rag_index_state (
              novel_id INTEGER PRIMARY KEY,
              provider_key TEXT NOT NULL,
              model_id TEXT NOT NULL,
              dimensions INTEGER NOT NULL,
              chunker_version TEXT NOT NULL,
              status TEXT NOT NULL,
              chunk_count INTEGER NOT NULL,
              vector_table TEXT NOT NULL,
              last_error TEXT NOT NULL,
              updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS rag_embedding_profiles (
              novel_id INTEGER PRIMARY KEY,
              profile_hash TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS rag_chunks (
              chunk_id TEXT PRIMARY KEY,
              novel_id INTEGER NOT NULL,
              chapter_number INTEGER NOT NULL,
              chunk_type TEXT NOT NULL,
              chunk_index INTEGER NOT NULL,
              start_position INTEGER NOT NULL,
              content TEXT NOT NULL,
              content_hash TEXT NOT NULL,
              file_path TEXT NOT NULL,
              title TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_rag_chunks_novel
              ON rag_chunks(novel_id, chapter_number, chunk_index);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async ValueTask EnsureNovelExistsAsync(long novelId, CancellationToken cancellationToken)
    {
        var novels = await _novels.GetNovelsAsync(cancellationToken);
        if (!novels.Any(novel => novel.Id == novelId))
        {
            throw new ArgumentException($"Novel '{novelId}' does not exist.", nameof(novelId));
        }
    }

    private async ValueTask<string> DatabasePathAsync(CancellationToken cancellationToken)
    {
        return Path.Combine(
            await AppDataDirectoryResolver.ResolveAsync(_options, cancellationToken),
            "rag",
            "index.sqlite");
    }

    private static async ValueTask<SqliteConnection> OpenConnectionAsync(
        string databasePath,
        CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false };
        var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void AddChunkParameters(SqliteCommand command, RagChunkPayload chunk)
    {
        command.Parameters.AddWithValue("$chunk_id", chunk.ChunkId);
        command.Parameters.AddWithValue("$novel_id", chunk.NovelId);
        command.Parameters.AddWithValue("$chapter_number", chunk.ChapterNumber);
        command.Parameters.AddWithValue("$chunk_type", chunk.ChunkType);
        command.Parameters.AddWithValue("$chunk_index", chunk.ChunkIndex);
        command.Parameters.AddWithValue("$start_position", chunk.StartPosition);
        command.Parameters.AddWithValue("$content", chunk.Content);
        command.Parameters.AddWithValue("$content_hash", chunk.ContentHash);
        command.Parameters.AddWithValue("$file_path", chunk.FilePath);
        command.Parameters.AddWithValue("$title", chunk.Title);
    }

    private static RagIndexStatePayload ReadState(SqliteDataReader reader)
    {
        return new RagIndexStatePayload(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt32(6),
            reader.GetString(7),
            reader.GetString(8),
            DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    private static RagChunkPayload ReadChunk(SqliteDataReader reader)
    {
        return new RagChunkPayload(
            reader.GetString(0),
            reader.GetInt64(1),
            reader.GetInt32(2),
            reader.GetString(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetString(9));
    }

    private static string HashContent(string content)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }

    private static int RuneCount(ReadOnlySpan<char> content)
    {
        var count = 0;
        foreach (var rune in content.EnumerateRunes()) count++;
        return count;
    }

    private static string RunesToString(Rune[] runes, int start, int count)
    {
        var builder = new StringBuilder();
        for (var i = start; i < start + count && i < runes.Length; i++)
        {
            builder.Append(runes[i]);
        }

        return builder.ToString();
    }

    private static void ValidateNovelId(long novelId)
    {
        if (novelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(novelId), novelId, "Novel id must be positive.");
        }
    }

    private sealed record TextSegment(string Text, int StartPosition);
}
