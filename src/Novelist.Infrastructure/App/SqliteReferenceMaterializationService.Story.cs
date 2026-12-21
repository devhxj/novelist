using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class SqliteReferenceMaterializationService
{
    private const int StoryPartSize = 12_000;
    private const string StoryVersion = "reviewed-v3-";

    public async ValueTask<ReferenceStoryProfile> BuildStoryProfileAsync(
        long novelId, long anchorId, string splitProfileId, Action<ReferenceStoryProgress>? report,
        CancellationToken cancellationToken)
    {
        ValidateReferenceInput(novelId, anchorId);
        var split = NormalizeProfileId(splitProfileId);
        var analyzer = _storyAnalyzer ?? throw new InvalidOperationException("尚未配置画像分析器。");
        var path = await EnsureSchemaAsync(cancellationToken);
        using var lease = AcquireBookLease(path, anchorId);
        await using var db = await OpenConnectionAsync(path, cancellationToken);
        var edition = await FindEditionAsync(db, novelId, anchorId, split, false, cancellationToken)
            ?? throw new InvalidOperationException("请先确认当前可用参考书的拆章方案。");
        var source = await ReadStoryTextAsync(edition, cancellationToken);
        var parts = await StoryPartsAsync(db, edition, source, edition.Count, cancellationToken);
        var model = await analyzer.SelectModelAsync(cancellationToken);
        var modelName = $"{model.Provider}/{model.Model}";
        var config = HashText(string.Join("|", StoryVersion, ReferenceStyleTaxonomy.Version, edition.Hash,
            HashText(model.Provider), HashText(model.Model), HashText(model.Reasoning)) + model.Version?.Profile);
        var generation = await StartDraftAsync(db, split, config, modelName, cancellationToken);
        var builder = new StoryProfileBuilder(source);
        var (completed, previous) = await ReplayStoryAsync(db, generation, parts, builder, cancellationToken);
        var newRequests = 0;
        if (completed > 0) report?.Invoke(new(completed, parts.Count, parts[completed - 1].Chapter, true));
        foreach (var part in parts.Skip(completed))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (notes, requests) = await ReviewPartAsync(part);
            await CheckAccessAsync(cancellationToken);
            builder.Append(part.Chapter, part.Start, part.End, notes);
            previous = StoryChecksum(previous, part, notes);
            await SaveNotesAsync(db, generation, part, notes with { Checksum = previous }, cancellationToken);
            completed++;
            newRequests += requests;
            report?.Invoke(new(completed, parts.Count, part.Chapter, false, newRequests));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = builder.ToProfile(anchorId, split, modelName, edition.Count) with { Generation = generation };
        if (result.Characters.Count + result.Events.Count + result.Craft.Count == 0)
        {
            await using var clear = db.CreateCommand();
            clear.CommandText = "DELETE FROM reference_story_profiles WHERE generation=$id AND published=0;";
            clear.Parameters.AddWithValue("$id", generation);
            await clear.ExecuteNonQueryAsync(cancellationToken);
            throw new InvalidOperationException("全书没有可验证的画像记录，请检查模型后重新分析。");
        }
        await ReadStoryTextAsync(edition, cancellationToken);
        if (await _databasePathResolver.ResolveAsync(cancellationToken) != path)
            throw new InvalidOperationException("工作区已切换，画像未发布。");

        await using var transaction = db.BeginTransaction();
        if (await FindEditionAsync(db, novelId, anchorId, split, false, cancellationToken, transaction) != edition)
            throw new InvalidOperationException("参考书来源或权限已变化，画像未发布。");
        // 在切换版本的同一事务内复核整条校验链，防止最后一次保存后又有分段被改动。
        var (_, persisted) = await ReplayStoryAsync(db, generation, parts, null, cancellationToken, transaction: transaction);
        if (persisted != previous)
            throw new InvalidOperationException("画像进度已变化，请继续分析。上次结果已保留。");
        await using var publish = db.CreateCommand();
        publish.Transaction = transaction;
        publish.CommandText = """
            DELETE FROM reference_story_profiles WHERE split_profile_id=$split AND published=1;
            UPDATE reference_story_profiles SET published=1 WHERE generation=$id AND published=0;
            SELECT changes();
            """;
        publish.Parameters.AddWithValue("$split", split);
        publish.Parameters.AddWithValue("$id", generation);
        if (Convert.ToInt64(await publish.ExecuteScalarAsync(cancellationToken)) != 1)
            throw new InvalidOperationException("画像进度已失效，未替换上次结果。");
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return result;

        async ValueTask<(ReviewedStoryNotes Notes, int Requests)> ReviewPartAsync(StoryPart part)
        {
            var text = source[part.Start..part.End];
            var requests = 0;
            var reported = 0;
            long tokens = 0;
            var passage = new StoryPassage(part.Chapter, part.Title, text, builder.Context(text), builder, CheckAccessAsync,
                count =>
                {
                    requests++;
                    if (count is not long total) return;
                    reported++;
                    tokens += total;
                });
            // 提取和审查读取相同的前情。整段通过校验后才把新证据加入下一段的上下文。
            var candidates = await analyzer.AnalyzeAsync(model, passage, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            builder.Validate(part.Chapter, part.Start, part.End, candidates);
            var verdicts = Array.Empty<StoryVerdict>();
            if (candidates.Characters.Length + candidates.Events.Length + candidates.Craft.Length > 0)
            {
                var review = passage with { Context = passage.Context + "\n" + builder.LinkedEvents(candidates.Events) };
                verdicts = await analyzer.ReviewAsync(model, review, candidates, cancellationToken);
            }
            var notes = ReviewedStoryNotes.Create(part.Chapter, candidates, verdicts) with
            {
                Usage = new(part.Chapter, requests, reported, tokens)
            };
            return (notes, requests);
        }

        async ValueTask CheckAccessAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (await _databasePathResolver.ResolveAsync(token) != path ||
                await FindEditionAsync(db, novelId, anchorId, split, false, token) != edition)
                throw new InvalidOperationException("参考书来源或权限已变化，画像分析已停止。");
        }
    }

    public async ValueTask<ReferenceStoryProfile?> GetStoryProfileAsync(
        long novelId, long anchorId, string? splitProfileId, int? throughChapter, CancellationToken cancellationToken)
    {
        ValidateReferenceInput(novelId, anchorId);
        var split = splitProfileId is null ? null : NormalizeProfileId(splitProfileId);
        var path = await EnsureSchemaAsync(cancellationToken);
        await using var db = await OpenConnectionAsync(path, cancellationToken);
        var edition = await FindEditionAsync(db, novelId, anchorId, split, true, cancellationToken);
        if (edition is null) return null;
        var through = throughChapter ?? edition.Count;
        if (through < 1 || through > edition.Count)
            throw new ArgumentOutOfRangeException(nameof(throughChapter), "查询章节超出了画像范围。");
        var source = await ReadStoryTextAsync(edition, cancellationToken);
        var parts = await StoryPartsAsync(db, edition, source, through, cancellationToken);
        var builder = new StoryProfileBuilder(source);
        await ReplayStoryAsync(db, edition.Generation!, parts, builder, cancellationToken, through);
        if (await _databasePathResolver.ResolveAsync(cancellationToken) != path ||
            await FindEditionAsync(db, novelId, anchorId, split, true, cancellationToken) != edition)
            throw new InvalidOperationException("工作区、参考书权限或画像版本已变化，请刷新后重试。");
        return builder.ToProfile(anchorId, edition.Split, edition.Model!, through) with { Generation = edition.Generation! };
    }

    private sealed record StoryEdition(string Split, string Path, string Hash, int Count, string? Generation, string? Model);
    private sealed record StoryPart(int Chapter, string Title, int Start, int End);

    private static async ValueTask<StoryEdition?> FindEditionAsync(SqliteConnection db, long novelId, long anchorId,
        string? split, bool published, CancellationToken token, SqliteTransaction? transaction = null)
    {
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT p.split_profile_id, a.source_path, p.source_hash, p.chapter_count, s.generation, s.model
            FROM reference_chapter_split_profiles p
            JOIN reference_anchors a ON a.anchor_id=p.anchor_id AND a.source_file_hash=p.source_hash
            LEFT JOIN reference_story_profiles s ON s.split_profile_id=p.split_profile_id AND s.published=1
              AND (s.generation GLOB $reviewed OR s.generation GLOB 'reviewed-v2-*')
            WHERE p.anchor_id=$anchor AND p.status=$confirmed AND ($split IS NULL OR p.split_profile_id=$split)
              AND ($published=0 OR s.generation IS NOT NULL)
              AND a.license_status IN ('user_provided','licensed','public_domain','unknown')
              AND ((a.novel_id=$novel AND $novel>0) OR
                  (COALESCE(a.novel_id,0)=0 AND a.corpus_visibility='workspace'))
            ORDER BY p.created_at DESC, p.split_profile_id DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$anchor", anchorId);
        command.Parameters.AddWithValue("$novel", novelId);
        command.Parameters.AddWithValue("$split", (object?)split ?? DBNull.Value);
        command.Parameters.AddWithValue("$published", published);
        command.Parameters.AddWithValue("$reviewed", StoryVersion + "*");
        command.Parameters.AddWithValue("$confirmed", ReferenceChapterSplitProfileStates.Confirmed);
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        return new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt32(3),
            row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5));
    }

    private static async ValueTask<string> ReadStoryTextAsync(StoryEdition edition, CancellationToken token)
    {
        SourceSnapshot source;
        try
        {
            source = await ReadSourceFileAsync(edition.Path, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("参考书原文不可读，请检查文件是否可用。", ex);
        }
        if (source.Hash != edition.Hash) throw new InvalidOperationException("原文已变化，请重新导入并确认拆章。");
        return source.NormalizedText;
    }

    private static async ValueTask<List<StoryPart>> StoryPartsAsync(
        SqliteConnection db, StoryEdition edition, string source, int through, CancellationToken token)
    {
        var boundaries = await ReadBoundariesAsync(db, edition.Split, token);
        if (boundaries.Count != edition.Count || through < 1) throw new InvalidOperationException("拆章记录不完整。");
        var parts = new List<StoryPart>();
        for (var i = 0; i < through; i++)
        {
            token.ThrowIfCancellationRequested();
            var b = boundaries[i];
            if (b.ChapterIndex != i + 1 || b.ContentStart < 0 || b.ContentStart >= b.ContentEnd ||
                b.ContentEnd > source.Length || HashText(source[b.ContentStart..b.ContentEnd]) != b.TextHash)
                throw new InvalidOperationException("正文与已确认的章节不一致，请重新拆章。");
            for (var start = b.ContentStart; start < b.ContentEnd;)
            {
                var end = Math.Min(start + StoryPartSize, b.ContentEnd);
                if (end < b.ContentEnd)
                {
                    var line = source.LastIndexOf('\n', end - 1, StoryPartSize / 2);
                    if (line >= start) end = line + 1;
                    if (char.IsHighSurrogate(source[end - 1])) end--;
                }
                if (!source.AsSpan(start, end - start).IsWhiteSpace())
                    parts.Add(new(b.ChapterIndex, b.Title, start, end));
                start = end;
            }
        }
        return parts;
    }

    private static async ValueTask<string> StartDraftAsync(
        SqliteConnection db, string split, string config, string model, CancellationToken token)
    {
        await using var transaction = db.BeginTransaction();
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM reference_story_profiles
            WHERE split_profile_id=$split AND published=0 AND (config_hash<>$config OR generation NOT GLOB $reviewed);
            INSERT INTO reference_story_profiles (generation, split_profile_id, config_hash, model)
            VALUES ($id,$split,$config,$model) ON CONFLICT(split_profile_id,published) DO NOTHING;
            SELECT generation FROM reference_story_profiles WHERE split_profile_id=$split AND published=0;
            """;
        command.Parameters.AddWithValue("$split", split);
        command.Parameters.AddWithValue("$config", config);
        command.Parameters.AddWithValue("$reviewed", StoryVersion + "*");
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$id", StoryVersion + Guid.NewGuid().ToString("N"));
        var generation = (string)(await command.ExecuteScalarAsync(token))!;
        transaction.Commit();
        return generation;
    }

    private static string StoryChecksum(string previous, StoryPart part, ReviewedStoryNotes notes) =>
        HashText(FormattableString.Invariant($"{previous}:{part.Chapter}:{part.Start}:{part.End}:") +
            SqliteJson.Serialize(notes with { Checksum = null }));

    // 每段依赖此前的全部记录，草稿只能从头连续复用。读取和发布则要求指定范围内的分段全部有效。
    private static async ValueTask<(int Completed, string Previous)> ReplayStoryAsync(
        SqliteConnection db, string generation, IReadOnlyList<StoryPart> parts,
        StoryProfileBuilder? builder, CancellationToken token, int? publishedThrough = null,
        SqliteTransaction? transaction = null)
    {
        var completed = 0;
        var previous = generation;
        var verify = generation.StartsWith(StoryVersion, StringComparison.Ordinal);
        var invalid = false;
        await using (var query = db.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT chapter_index, part_start, part_end, notes FROM reference_story_notes
                WHERE generation=$id AND ($through IS NULL OR chapter_index<=$through)
                ORDER BY chapter_index, part_start;
                """;
            query.Parameters.AddWithValue("$id", generation);
            query.Parameters.AddWithValue("$through", (object?)publishedThrough ?? DBNull.Value);
            await using var reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                token.ThrowIfCancellationRequested();
                if (completed == parts.Count) { invalid = true; break; }
                var part = parts[completed];
                if (reader.GetInt64(0) != part.Chapter || reader.GetInt64(1) != part.Start ||
                    reader.GetInt64(2) != part.End) { invalid = true; break; }
                try
                {
                    var notes = SqliteJson.Deserialize<ReviewedStoryNotes>(reader.GetString(3));
                    if (notes is null || (verify && notes.Checksum != StoryChecksum(previous, part, notes)))
                    {
                        invalid = true;
                        break;
                    }
                    builder?.Append(part.Chapter, part.Start, part.End, notes);
                    previous = notes.Checksum ?? previous;
                    completed++;
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
                {
                    invalid = true;
                    break;
                }
            }
        }
        if (transaction is not null && (invalid || completed != parts.Count))
            throw new InvalidOperationException("画像进度不完整，请继续分析。上次结果已保留。");
        if (publishedThrough.HasValue && (invalid || completed != parts.Count))
            throw new InvalidOperationException("画像已更新或数据不完整，请刷新或重新分析。");
        // 仅草稿续跑会走到这里。丢弃损坏位置及后续依赖它的记录，保留通过校验的部分。
        if (invalid)
        {
            await using var cleanup = db.CreateCommand();
            cleanup.CommandText = """
                DELETE FROM reference_story_notes WHERE generation=$id
                  AND ($empty OR (chapter_index,part_start)>($chapter,$start))
                  AND EXISTS (SELECT 1 FROM reference_story_profiles WHERE generation=$id AND published=0);
                """;
            cleanup.Parameters.AddWithValue("$id", generation);
            cleanup.Parameters.AddWithValue("$empty", completed == 0);
            cleanup.Parameters.AddWithValue("$chapter", completed == 0 ? 0 : parts[completed - 1].Chapter);
            cleanup.Parameters.AddWithValue("$start", completed == 0 ? 0 : parts[completed - 1].Start);
            await cleanup.ExecuteNonQueryAsync(token);
        }
        return (completed, previous);
    }

    private static async ValueTask SaveNotesAsync(
        SqliteConnection db, string generation, StoryPart part, ReviewedStoryNotes notes, CancellationToken token)
    {
        await using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO reference_story_notes (generation, chapter_index, part_start, part_end, notes)
            VALUES ($id,$chapter,$start,$end,$notes);
            """;
        BindPart(command, generation, part);
        command.Parameters.AddWithValue("$notes", SqliteJson.Serialize(notes));
        await command.ExecuteNonQueryAsync(token);
    }

    private static void BindPart(SqliteCommand command, string generation, StoryPart part)
    {
        command.Parameters.AddWithValue("$id", generation);
        command.Parameters.AddWithValue("$chapter", part.Chapter);
        command.Parameters.AddWithValue("$start", part.Start);
        command.Parameters.AddWithValue("$end", part.End);
    }
}
