using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

internal sealed partial class AuthorPackStore
{
    // 本地包绑定建立时的画像版本。画像重建或私有来源被移除后，旧包不得继续使用。
    internal static async ValueTask<bool> AvailableAsync(string path, AuthorPack pack, CancellationToken token)
    {
        if (pack.Imported) return true;
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await db.OpenAsync(token);
        return await SourcesMatchAsync(db, pack, token);
    }

    private static async ValueTask<bool> SourcesMatchAsync(SqliteConnection db, AuthorPack pack,
        CancellationToken token, SqliteTransaction? transaction = null)
    {
        await using var query = db.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT 1 FROM reference_anchors a
            JOIN reference_chapter_split_profiles p ON p.anchor_id=a.anchor_id AND p.source_hash=a.source_file_hash
            JOIN reference_story_profiles s ON s.split_profile_id=p.split_profile_id AND s.published=1
            WHERE a.anchor_id=$anchor AND p.split_profile_id=$split AND s.generation=$generation
              AND a.source_file_hash=$hash AND a.author=$author AND p.status=$status
              AND a.license_status IN ('user_provided','licensed','public_domain','unknown')
              AND ((a.novel_id=$novel AND $novel>0) OR
                   (COALESCE(a.novel_id,0)=0 AND a.corpus_visibility='workspace'))
            """;
        query.Parameters.AddWithValue("$author", pack.Author);
        query.Parameters.AddWithValue("$novel", pack.NovelId);
        query.Parameters.AddWithValue("$status", ReferenceChapterSplitProfileStates.Confirmed);
        var anchor = query.Parameters.Add("$anchor", SqliteType.Integer);
        var split = query.Parameters.Add("$split", SqliteType.Text);
        var hash = query.Parameters.Add("$hash", SqliteType.Text);
        var generation = query.Parameters.Add("$generation", SqliteType.Text);
        foreach (var source in pack.Sources)
        {
            anchor.Value = source.AnchorId;
            split.Value = source.SplitProfileId;
            hash.Value = source.SourceHash;
            generation.Value = source.Generation;
            if (await query.ExecuteScalarAsync(token) is null) return false;
        }
        return true;
    }

    // 同一范围内每个画像版本只留最近一份摘要，画像删除或替换时一并清除。
    public async ValueTask EnsureSummariesAsync(CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS author_book_summaries(
              novel_id INTEGER NOT NULL,
              generation TEXT NOT NULL REFERENCES reference_story_profiles(generation) ON DELETE CASCADE,
              config TEXT NOT NULL, document TEXT NOT NULL, checksum TEXT NOT NULL,
              PRIMARY KEY(generation,novel_id));
            """;
        await cmd.ExecuteNonQueryAsync(token);
    }

    internal static string Hash(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    internal static string SummaryKey(AuthorPack pack, AuthorPackSource source, StoryAnalysisModel model)
    {
        // 归纳提示或证据含义变化时更新版本，使旧摘要失效。
        return Hash(JsonSerializer.Serialize(new[]
        {
            "author-book-v1", pack.NovelId.ToString(System.Globalization.CultureInfo.InvariantCulture), pack.Author,
            source.AnchorId.ToString(System.Globalization.CultureInfo.InvariantCulture), source.SplitProfileId,
            source.SourceHash, source.Generation, model.Provider, model.Model, model.Reasoning, model.Version?.Profile ?? ""
        }, SqliteJson.TypeInfo<string[]>()));
    }

    public async ValueTask<AuthorTechnique[]?> ReadSummaryAsync(long novelId, string generation, string config,
        CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT document, checksum FROM author_book_summaries
            WHERE novel_id=$novel AND generation=$generation AND config=$config
            """;
        cmd.Parameters.AddWithValue("$novel", novelId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$config", config);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var data = reader.GetString(0);
        if (Hash(config + data) != reader.GetString(1)) return null;
        try { return JsonSerializer.Deserialize(data, Json.AuthorTechniqueArray); }
        catch (JsonException) { return null; }
    }

    public async ValueTask SaveSummaryAsync(AuthorPack pack, string generation, string config, string data,
        CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        await using var transaction = db.BeginTransaction();
        if (!await SourcesMatchAsync(db, pack, token, transaction))
            throw new InvalidOperationException("参考书来源或版本已变化，本次未保存。");
        await using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO author_book_summaries(novel_id,generation,config,document,checksum)
            VALUES ($novel,$generation,$config,$document,$checksum)
            ON CONFLICT(generation,novel_id) DO UPDATE SET
              config=excluded.config,document=excluded.document,checksum=excluded.checksum
            """;
        cmd.Parameters.AddWithValue("$novel", pack.NovelId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$config", config);
        cmd.Parameters.AddWithValue("$document", data);
        cmd.Parameters.AddWithValue("$checksum", Hash(config + data));
        await cmd.ExecuteNonQueryAsync(token);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }
}
