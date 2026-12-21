using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Infrastructure.App;

public sealed partial class SqliteReferenceMaterializationService : IReferenceMaterializationService, IReferenceChapterIndexService,
    IReferenceStoryProfileService
{
    private const long MaxSourceBytes = 20L * 1024L * 1024L;
    private const string WorkspaceCorpusVisibility = "workspace";
    private static readonly Regex MarkdownHeadingPattern = new(
        @"^\s{0,3}#{1,6}\s+(?<title>.+?)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex TableOfContentsLinkSuffixPattern = new(
        @"\s*[（(]\s*(?:text|chapter)\d+\.html\s*[)）]\s*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly AppInitializationOptions _options;
    private readonly IReferenceChapterIndexAnalyzer? _indexAnalyzer;
    private readonly IReferenceStoryAnalyzer? _storyAnalyzer;
    private readonly IReferenceCorpusDatabasePathResolver _databasePathResolver;
    private readonly IReferenceMaterializationModelPreflight _modelPreflight;
    private readonly SqliteReferenceMaterializationRunStore _runStore;
    private readonly IReferenceMaterializationSemanticSearch _semanticSearch;
    private readonly Action? _onWorkEnqueued;
    private readonly IBridgeEventSink? _events;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    public SqliteReferenceMaterializationService(
        AppInitializationOptions? options = null,
        IReferenceCorpusDatabasePathResolver? databasePathResolver = null,
        IReferenceMaterializationModelPreflight? modelPreflight = null,
        IReferenceMaterializationSemanticSearch? semanticSearch = null,
        Action? onWorkEnqueued = null,
        IBridgeEventSink? events = null,
        IReferenceChapterIndexAnalyzer? indexAnalyzer = null,
        IReferenceStoryAnalyzer? storyAnalyzer = null)
    {
        _options = options ?? new AppInitializationOptions();
        _databasePathResolver = databasePathResolver ?? new ReferenceCorpusDatabasePathResolver(_options);
        _modelPreflight = modelPreflight ?? new ReferenceMaterializationModelPreflight(
            new FileSystemAppSettingsService(_options),
            new StandardChatCompletionClient(new FileSystemLlmConfigurationService(_options)),
            new FileSystemEmbeddingSettingsService(_options),
            new HybridEmbeddingClient());
        _runStore = new SqliteReferenceMaterializationRunStore(_databasePathResolver);
        _semanticSearch = semanticSearch ?? new SqliteReferenceMaterializationSemanticSearch(
            _options,
            _databasePathResolver,
            new FileSystemEmbeddingSettingsService(_options),
            new HybridEmbeddingClient(),
            new SqliteVecTableProvisioner());
        _onWorkEnqueued = onWorkEnqueued;
        _events = events;
        _indexAnalyzer = indexAnalyzer;
        _storyAnalyzer = storyAnalyzer;
    }

    public async ValueTask<ReferenceChapterSplitProfilePayload?> GetLatestChapterSplitProfileAsync(
        GetLatestReferenceChapterSplitProfilePayload input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateReferenceInput(input.NovelId, input.AnchorId);
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var databasePath = await EnsureSchemaAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT p.split_profile_id, p.anchor_id, p.source_hash, p.split_mode,
                       p.status, p.chapter_count,
                       p.model_provider, p.model_id
                FROM reference_chapter_split_profiles p
                JOIN reference_anchors a ON a.anchor_id = p.anchor_id
                WHERE p.anchor_id = $anchor_id
                  AND p.status <> $stale
                  AND (
                    a.novel_id = $novel_id OR
                    ((a.novel_id IS NULL OR a.novel_id = 0) AND a.corpus_visibility = $workspace_visibility)
                  )
                ORDER BY p.created_at DESC, p.split_profile_id DESC
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$anchor_id", input.AnchorId);
            command.Parameters.AddWithValue("$stale", ReferenceChapterSplitProfileStates.Stale);
            command.Parameters.AddWithValue("$novel_id", input.NovelId);
            command.Parameters.AddWithValue("$workspace_visibility", WorkspaceCorpusVisibility);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var profile = ReadProfile(reader);
            var boundaries = await ReadBoundariesAsync(connection, profile.ProfileId, cancellationToken);
            return ToPayload(profile, boundaries);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async ValueTask<ReferenceChapterSplitProfilePayload> AnalyzeBookAsync(
        ReferenceChapterIndexRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateReferenceInput(request.NovelId, request.AnchorId);
        if (request.Mode is not (ReferenceChapterSplitModes.Agent or ReferenceChapterSplitModes.Agy))
            throw new ArgumentException("未知的拆章执行器。", nameof(request));
        if (_indexAnalyzer is null)
            throw new InvalidOperationException("未配置全书拆章代理。");

        using var checkpoints = request.Mode == ReferenceChapterSplitModes.Agent
            ? new ChapterIndexStore(await EnsureSchemaAsync(cancellationToken), request) : null;
        var source = await ReadCurrentSourceAsync(request.NovelId, request.AnchorId, cancellationToken);
        if (!string.Equals(source.Hash, request.SourceHash, StringComparison.Ordinal))
            throw new InvalidOperationException("参考书版本已变化，请刷新后重新选择拆章。");
        ReferenceChapterIndex index;
        try
        {
            index = await _indexAnalyzer.AnalyzeAsync(request, source.NormalizedText,
                progress => _events?.EmitAsync(ReferenceChapterSplitProgress.EventName, progress, cancellationToken)
                    ?? ValueTask.CompletedTask, cancellationToken, checkpoints);
        }
        catch (BridgeRequestException ex)
        {
            throw new ReferenceMaterializationException(ReferenceMaterializationErrorCodes.LlmRequestFailed, ex.Message);
        }
        catch (InvalidOperationException ex) when (ex is not ReferenceMaterializationException)
        {
            throw new ReferenceMaterializationException(ReferenceMaterializationErrorCodes.LlmOutputInvalid, ex.Message);
        }

        IReadOnlyList<ChapterBoundary> boundaries;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            boundaries = BuildIndexedBoundaries(source.NormalizedText, index.HeadingLines, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            // A globally invalid index (e.g. empty chapters across windows) must not be replayed forever.
            if (checkpoints is not null) await checkpoints.ClearInvalidAsync(CancellationToken.None);
            throw new ReferenceMaterializationException(ReferenceMaterializationErrorCodes.ChapterSplitOutputInvalid, ex.Message);
        }

        // PersistProfileAsync re-reads and checks the source under the same lock as the insert.
        return await PersistProfileAsync(request.NovelId, request.AnchorId, source, request.Mode,
            index, boundaries, cancellationToken, checkpoints);
    }

    private static IReadOnlyList<ChapterBoundary> BuildIndexedBoundaries(
        string source, IReadOnlyList<int> lines, CancellationToken cancellationToken)
    {
        if (lines.Count == 0)
            throw new ArgumentException("未找到章节标题，请检查原文后重新拆章。");

        var headings = new List<Heading>(lines.Count);
        var number = 0;
        foreach (var line in EnumerateLines(source))
        {
            number++;
            if ((number & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (number != lines[headings.Count]) continue;
            var text = source[line.Start..line.End];
            var match = MarkdownHeadingPattern.Match(text);
            var title = NormalizeTitle(match.Success ? match.Groups["title"].Value : text);
            headings.Add(new Heading(line.Start, line.NextStart, title));
            if (headings.Count == lines.Count) break;
        }
        if (headings.Count != lines.Count)
            throw new ArgumentException("章节标题行号越界、重复或未按原文顺序排列。");

        // A book can have a single titled chapter. Never silently drop an empty chapter.
        var body = ExcludeLeadingTableOfContentsHeadings(source, headings);
        var boundaries = new List<ChapterBoundary>(body.Count);
        for (var index = 0; index < body.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var heading = body[index];
            var nextStart = index + 1 < body.Count ? body[index + 1].HeadingStart : source.Length;
            var contentStart = SkipLeadingWhitespace(source, heading.LineEnd);
            var contentEnd = TrimTrailingWhitespace(source, nextStart);
            if (contentEnd <= contentStart)
                throw new ArgumentException("章节标题下缺少正文。");

            boundaries.Add(new ChapterBoundary(index + 1, heading.Title, heading.HeadingStart,
                contentStart, contentEnd, HashText(source[contentStart..contentEnd])));
        }
        return boundaries;
    }

    public async ValueTask<ReferenceChapterSplitProfilePayload> ConfirmChapterSplitAsync(
        ConfirmReferenceChapterSplitPayload input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateReferenceInput(input.NovelId, input.AnchorId);
        var profileId = NormalizeProfileId(input.SplitProfileId);
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var databasePath = await EnsureSchemaAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            var profile = await ReadProfileAsync(connection, input.NovelId, input.AnchorId, profileId, cancellationToken)
                ?? throw new ArgumentException("Chapter split profile does not exist.", nameof(input));
            var source = await ReadCurrentSourceAsync(
                input.NovelId,
                input.AnchorId,
                cancellationToken,
                requireAnchorSourceHash: false);
            if (!string.Equals(profile.SourceHash, source.Hash, StringComparison.Ordinal))
            {
                await MarkProfileStaleAsync(connection, profileId, cancellationToken);
                throw new InvalidOperationException("Reference source changed after chapter split preview. Rebuild the source and analyze chapters again.");
            }

            if (profile.Status is ReferenceChapterSplitProfileStates.Stale or ReferenceChapterSplitProfileStates.Confirmed)
            {
                throw new InvalidOperationException("Chapter split profile is not available for confirmation.");
            }

            await using (var update = connection.CreateCommand())
            {
                update.CommandText = """
                    UPDATE reference_chapter_split_profiles
                    SET status = $status,
                        confirmed_at = $confirmed_at
                    WHERE split_profile_id = $split_profile_id;
                    """;
                update.Parameters.AddWithValue("$status", ReferenceChapterSplitProfileStates.Confirmed);
                update.Parameters.AddWithValue("$confirmed_at", FormatTimestamp(DateTimeOffset.UtcNow));
                update.Parameters.AddWithValue("$split_profile_id", profileId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            var boundaries = await ReadBoundariesAsync(connection, profileId, cancellationToken);
            return ToPayload(profile with { Status = ReferenceChapterSplitProfileStates.Confirmed }, boundaries);
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async ValueTask<ReferenceChapterSplitProfilePayload> PersistProfileAsync(
        long novelId,
        long anchorId,
        SourceSnapshot source,
        string splitMode,
        ReferenceChapterIndex index,
        IReadOnlyList<ChapterBoundary> boundaries,
        CancellationToken cancellationToken,
        ChapterIndexStore? checkpoints)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var databasePath = await EnsureSchemaAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
            var current = await ReadCurrentSourceAsync(novelId, anchorId, cancellationToken);
            if (!string.Equals(current.Hash, source.Hash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Reference source changed while chapter split analysis was running.");
            }

            var profileId = Guid.NewGuid().ToString("N");
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using (var insertProfile = connection.CreateCommand())
            {
                insertProfile.Transaction = transaction;
                insertProfile.CommandText = """
                    INSERT INTO reference_chapter_split_profiles (
                      split_profile_id, anchor_id, source_hash, split_mode,
                      model_provider, model_id, status, chapter_count, created_at)
                    VALUES (
                      $split_profile_id, $anchor_id, $source_hash, $split_mode,
                      $model_provider, $model_id, $status, $chapter_count, $created_at);
                    """;
                insertProfile.Parameters.AddWithValue("$split_profile_id", profileId);
                insertProfile.Parameters.AddWithValue("$anchor_id", anchorId);
                insertProfile.Parameters.AddWithValue("$source_hash", source.Hash);
                insertProfile.Parameters.AddWithValue("$split_mode", splitMode);
                insertProfile.Parameters.AddWithValue("$model_provider", index.ProviderName);
                insertProfile.Parameters.AddWithValue("$model_id", index.ModelId);
                insertProfile.Parameters.AddWithValue("$status", ReferenceChapterSplitProfileStates.Validated);
                insertProfile.Parameters.AddWithValue("$chapter_count", boundaries.Count);
                insertProfile.Parameters.AddWithValue("$created_at", FormatTimestamp(DateTimeOffset.UtcNow));
                await insertProfile.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var boundary in boundaries)
            {
                await using var insertBoundary = connection.CreateCommand();
                insertBoundary.Transaction = transaction;
                insertBoundary.CommandText = """
                    INSERT INTO reference_chapter_split_boundaries (
                      split_profile_id, chapter_index, title, heading_start, content_start, content_end, text_hash)
                    VALUES (
                      $split_profile_id, $chapter_index, $title, $heading_start, $content_start, $content_end, $text_hash);
                    """;
                insertBoundary.Parameters.AddWithValue("$split_profile_id", profileId);
                insertBoundary.Parameters.AddWithValue("$chapter_index", boundary.ChapterIndex);
                insertBoundary.Parameters.AddWithValue("$title", boundary.Title);
                insertBoundary.Parameters.AddWithValue("$heading_start", boundary.HeadingStart);
                insertBoundary.Parameters.AddWithValue("$content_start", boundary.ContentStart);
                insertBoundary.Parameters.AddWithValue("$content_end", boundary.ContentEnd);
                insertBoundary.Parameters.AddWithValue("$text_hash", boundary.TextHash);
                await insertBoundary.ExecuteNonQueryAsync(cancellationToken);
            }

            if (checkpoints is not null) await checkpoints.ClearAsync(connection, transaction, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken);
            var profile = new StoredProfile(
                profileId,
                anchorId,
                source.Hash,
                splitMode,
                ReferenceChapterSplitProfileStates.Validated,
                boundaries.Count,
                index.ProviderName,
                index.ModelId);
            return ToPayload(profile, boundaries);
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async ValueTask<SourceSnapshot> ReadCurrentSourceAsync(
        long novelId,
        long anchorId,
        CancellationToken cancellationToken,
        bool requireAnchorSourceHash = true)
    {
        var databasePath = await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
        var anchor = await ReadAnchorSourceAsync(connection, novelId, anchorId, cancellationToken)
            ?? throw new ArgumentException("Reference source does not exist or is not accessible.", nameof(anchorId));
        var source = await ReadSourceFileAsync(anchor.SourcePath, cancellationToken);
        if (requireAnchorSourceHash && !string.Equals(anchor.SourceHash, source.Hash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Reference source changed. Rebuild the source before configuring chapter split.");
        }

        return source;
    }

    private async ValueTask<string> EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        var databasePath = await _databasePathResolver.ResolveAsync(cancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await using var connection = await OpenConnectionAsync(databasePath, cancellationToken);
        await ReferenceCorpusSchemaProvisioner.EnsureCoreTablesAsync(connection, cancellationToken);
        return databasePath;
    }

    private static async ValueTask<AnchorSource?> ReadAnchorSourceAsync(
        SqliteConnection connection,
        long novelId,
        long anchorId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT source_path, source_file_hash
            FROM reference_anchors
            WHERE anchor_id = $anchor_id
              AND (
                novel_id = $novel_id OR
                ((novel_id IS NULL OR novel_id = 0) AND corpus_visibility = $workspace_visibility)
              );
            """;
        command.Parameters.AddWithValue("$anchor_id", anchorId);
        command.Parameters.AddWithValue("$novel_id", novelId);
        command.Parameters.AddWithValue("$workspace_visibility", WorkspaceCorpusVisibility);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new AnchorSource(reader.GetString(0), reader.GetString(1))
            : null;
    }

    private static async ValueTask<StoredProfile?> ReadProfileAsync(
        SqliteConnection connection,
        long novelId,
        long anchorId,
        string profileId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.split_profile_id, p.anchor_id, p.source_hash, p.split_mode,
                   p.status, p.chapter_count,
                   p.model_provider, p.model_id
            FROM reference_chapter_split_profiles p
            JOIN reference_anchors a ON a.anchor_id = p.anchor_id
            WHERE p.split_profile_id = $split_profile_id
              AND p.anchor_id = $anchor_id
              AND (
                a.novel_id = $novel_id OR
                ((a.novel_id IS NULL OR a.novel_id = 0) AND a.corpus_visibility = $workspace_visibility)
              );
            """;
        command.Parameters.AddWithValue("$split_profile_id", profileId);
        command.Parameters.AddWithValue("$anchor_id", anchorId);
        command.Parameters.AddWithValue("$novel_id", novelId);
        command.Parameters.AddWithValue("$workspace_visibility", WorkspaceCorpusVisibility);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadProfile(reader);
    }

    private static StoredProfile ReadProfile(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetInt64(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetInt32(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7));

    private static async ValueTask<IReadOnlyList<ChapterBoundary>> ReadBoundariesAsync(
        SqliteConnection connection,
        string profileId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT chapter_index, title, heading_start, content_start, content_end, text_hash
            FROM reference_chapter_split_boundaries
            WHERE split_profile_id = $split_profile_id
            ORDER BY chapter_index ASC;
            """;
        command.Parameters.AddWithValue("$split_profile_id", profileId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var boundaries = new List<ChapterBoundary>();
        while (await reader.ReadAsync(cancellationToken))
        {
            boundaries.Add(new ChapterBoundary(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetString(5)));
        }

        return boundaries;
    }

    private static async ValueTask MarkProfileStaleAsync(
        SqliteConnection connection,
        string profileId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE reference_chapter_split_profiles
            SET status = $status
            WHERE split_profile_id = $split_profile_id;
            """;
        command.Parameters.AddWithValue("$status", ReferenceChapterSplitProfileStates.Stale);
        command.Parameters.AddWithValue("$split_profile_id", profileId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static List<Heading> ExcludeLeadingTableOfContentsHeadings(
        string source,
        List<Heading> headings)
    {
        if (headings.Count < 4 ||
            !ContainsTableOfContentsMarker(source[..headings[0].HeadingStart]))
        {
            return headings;
        }

        var normalizedTitles = headings
            .Select(heading => NormalizeTableOfContentsTitle(heading.Title))
            .ToArray();
        for (var bodyStart = 2; bodyStart * 2 <= headings.Count; bodyStart++)
        {
            if (!headings.Take(bodyStart).Any(heading => TableOfContentsLinkSuffixPattern.IsMatch(heading.Title)) ||
                !Enumerable.Range(0, bodyStart).All(index =>
                    string.Equals(normalizedTitles[index], normalizedTitles[bodyStart + index], StringComparison.Ordinal)))
            {
                continue;
            }

            return headings[bodyStart..];
        }

        return headings;
    }

    private static bool ContainsTableOfContentsMarker(string prefix) =>
        EnumerateLines(prefix)
            .Select(line => prefix[line.Start..line.End].Trim())
            .Any(line => line.Equals("目录", StringComparison.Ordinal) ||
                         line.Equals("目錄", StringComparison.Ordinal) ||
                         line.Equals("contents", StringComparison.OrdinalIgnoreCase) ||
                         line.Equals("table of contents", StringComparison.OrdinalIgnoreCase));

    private static string NormalizeTableOfContentsTitle(string value) =>
        string.Join(
            " ",
            TableOfContentsLinkSuffixPattern
                .Replace(value, string.Empty)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static IEnumerable<SourceLine> EnumerateLines(string source)
    {
        var start = 0;
        while (start < source.Length)
        {
            var newline = source.IndexOf('\n', start);
            if (newline < 0)
            {
                yield return new SourceLine(start, source.Length, source.Length);
                yield break;
            }

            yield return new SourceLine(start, newline, newline + 1);
            start = newline + 1;
        }
    }

    private static int SkipLeadingWhitespace(string source, int offset)
    {
        while (offset < source.Length && char.IsWhiteSpace(source[offset]))
        {
            offset++;
        }

        return offset;
    }

    private static int TrimTrailingWhitespace(string source, int offset)
    {
        while (offset > 0 && char.IsWhiteSpace(source[offset - 1]))
        {
            offset--;
        }

        return offset;
    }

    private static void ValidateReferenceInput(long novelId, long anchorId)
    {
        if (novelId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(novelId), "Novel id cannot be negative.");
        }

        if (anchorId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(anchorId), "Anchor id must be positive.");
        }
    }

    private static string NormalizeProfileId(string value)
    {
        var profileId = value?.Trim() ?? string.Empty;
        if (profileId.Length is 0 or > 128)
        {
            throw new ArgumentException("Chapter split profile id is required.", nameof(value));
        }

        return profileId;
    }

    private static string NormalizeTitle(string value)
    {
        var title = value.Trim();
        if (title.Length == 0 || title.Length > 200)
        {
            throw new ArgumentException("Chapter title is invalid.", nameof(value));
        }

        return title;
    }

    private static async ValueTask<SourceSnapshot> ReadSourceFileAsync(string sourcePath, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length <= 0 || info.Length > MaxSourceBytes)
        {
            throw new InvalidOperationException("Reference source is unavailable for chapter split.");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        var decoded = Encoding.UTF8.GetString(bytes);
        if (decoded.Length > 0 && decoded[0] == '\uFEFF')
        {
            decoded = decoded[1..];
        }

        var normalized = decoded
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException("Reference source is empty after normalization.");
        }

        return new SourceSnapshot(normalized, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static async ValueTask<SqliteConnection> OpenConnectionAsync(string databasePath, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
            ForeignKeys = true
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static string HashText(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static string FormatTimestamp(DateTimeOffset value) => value.UtcDateTime.ToString("O");

    private static ReferenceChapterSplitProfilePayload ToPayload(
        StoredProfile profile,
        IReadOnlyList<ChapterBoundary> boundaries)
    {
        return new ReferenceChapterSplitProfilePayload(
            profile.ProfileId,
            profile.AnchorId,
            profile.SourceHash,
            profile.SplitMode,
            profile.Status,
            profile.ChapterCount,
            boundaries.Select(boundary => new ReferenceChapterSplitBoundaryPayload(
                boundary.ChapterIndex,
                boundary.Title,
                boundary.HeadingStart,
                boundary.ContentStart,
                boundary.ContentEnd,
                boundary.TextHash)).ToArray(),
            profile.ModelProvider,
            profile.ModelId);
    }

    private sealed record AnchorSource(string SourcePath, string SourceHash);
    private sealed record SourceSnapshot(string NormalizedText, string Hash);
    private sealed record Heading(int HeadingStart, int LineEnd, string Title);
    private sealed record SourceLine(int Start, int End, int NextStart);
    private sealed record ChapterBoundary(
        int ChapterIndex,
        string Title,
        int HeadingStart,
        int ContentStart,
        int ContentEnd,
        string TextHash);
    private sealed record StoredProfile(
        string ProfileId,
        long AnchorId,
        string SourceHash,
        string SplitMode,
        string Status,
        int ChapterCount,
        string? ModelProvider,
        string? ModelId);
}
