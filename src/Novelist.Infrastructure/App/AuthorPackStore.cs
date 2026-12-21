using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;

namespace Novelist.Infrastructure.App;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(AuthorPack))]
[JsonSerializable(typeof(AuthorPackBinding))]
[JsonSerializable(typeof(PortableAuthorPack))]
[JsonSerializable(typeof(AuthorTechnique[]))]
internal sealed partial class AuthorPackJson : JsonSerializerContext;

internal sealed record PortableAuthorPack(int Format, string Name, string Author, int Books, AuthorTechnique[] Techniques);

internal sealed partial class AuthorPackStore(string path)
{
    private static AuthorPackJson Json => AuthorPackJson.Default;

    private async ValueTask<SqliteConnection> OpenAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, ForeignKeys = true, Pooling = false }.ToString());
        try
        {
            await db.OpenAsync(token);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS author_packs(
                  id TEXT PRIMARY KEY, novel_id INTEGER NOT NULL, version INTEGER NOT NULL, document TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS author_pack_bindings(
                  novel_id INTEGER NOT NULL CHECK(novel_id>0), chapter INTEGER NOT NULL CHECK(chapter>=0),
                  pack_id TEXT REFERENCES author_packs(id) ON DELETE SET NULL, binding TEXT NOT NULL,
                  PRIMARY KEY(novel_id,chapter));
                """;
            await cmd.ExecuteNonQueryAsync(token);
            return db;
        }
        catch { await db.DisposeAsync(); throw; }
    }

    public async ValueTask<AuthorPack[]> ListAsync(long novelId, CancellationToken token, string? id = null)
    {
        await using var db = await OpenAsync(token);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT id, novel_id, version, document FROM author_packs
            WHERE novel_id IN (0,$novel) AND ($id IS NULL OR id=$id) ORDER BY novel_id DESC, rowid DESC
            """;
        cmd.Parameters.AddWithValue("$novel", novelId);
        cmd.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        await using var rows = await cmd.ExecuteReaderAsync(token);
        List<AuthorPack> packs = [];
        while (await rows.ReadAsync(token))
        {
            var pack = JsonSerializer.Deserialize(rows.GetString(3), Json.AuthorPack);
            if (pack is null || pack.Id != rows.GetString(0) || pack.NovelId != rows.GetInt64(1) ||
                pack.Version != rows.GetInt32(2)) throw new InvalidOperationException("作者包记录损坏。");
            packs.Add(pack);
        }
        return packs.ToArray();
    }

    public async ValueTask SaveAsync(AuthorPack pack, CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        await using var transaction = db.BeginTransaction();
        if (!pack.Imported && !await SourcesMatchAsync(db, pack, token, transaction))
            throw new InvalidOperationException("来源或画像版本已变化，未发布作者包。");
        await using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = pack.Version == 1
            ? "INSERT INTO author_packs(id,novel_id,version,document) VALUES($id,$novel,$version,$json)"
            : """
              UPDATE author_packs SET version=$version, document=$json
              WHERE id=$id AND novel_id=$novel AND version=$version-1
              """;
        cmd.Parameters.AddWithValue("$id", pack.Id);
        cmd.Parameters.AddWithValue("$novel", pack.NovelId);
        cmd.Parameters.AddWithValue("$version", pack.Version);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(pack, Json.AuthorPack));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("作者包已变化，请刷新后再试。");
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    public async ValueTask DeleteAsync(long novelId, string id, CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM author_packs WHERE id=$id AND novel_id=$novel";
        cmd.Parameters.AddWithValue("$novel", novelId);
        cmd.Parameters.AddWithValue("$id", id);
        if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("只能在作者包所属范围内移除。");
    }

    public async ValueTask<AuthorPackSelection> SelectionAsync(long novelId, int? chapter, CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT chapter, pack_id, binding FROM author_pack_bindings WHERE novel_id=$novel AND chapter IN (0,$chapter)";
        cmd.Parameters.AddWithValue("$novel", novelId);
        cmd.Parameters.AddWithValue("$chapter", chapter ?? 0);
        AuthorPackBinding? work = null, local = null;
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            // 删除作者包后外键会置空。保留本章的停用状态，避免自动套用作品默认写法。
            var binding = rows.IsDBNull(1) ? new AuthorPackBinding("", new()) :
                JsonSerializer.Deserialize(rows.GetString(2), Json.AuthorPackBinding);
            if (binding is null || !rows.IsDBNull(1) && binding.PackId != rows.GetString(1))
                throw new InvalidOperationException("作者包选择记录损坏，请重新选择。");
            if (rows.GetInt32(0) == 0) work = binding;
            else local = binding;
        }
        return new(work, local);
    }

    public async ValueTask BindAsync(long novelId, int? chapter, AuthorPackBinding? binding, int version, CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        await using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$novel", novelId);
        cmd.Parameters.AddWithValue("$chapter", chapter ?? 0);
        if (binding is null)
        {
            cmd.CommandText = "DELETE FROM author_pack_bindings WHERE novel_id=$novel AND chapter=$chapter";
            await cmd.ExecuteNonQueryAsync(token);
            return;
        }
        cmd.CommandText = """
            INSERT INTO author_pack_bindings(novel_id,chapter,pack_id,binding)
            SELECT $novel,$chapter,$id,$binding WHERE $id IS NULL OR EXISTS
              (SELECT 1 FROM author_packs WHERE id=$id AND novel_id IN (0,$novel) AND version=$version)
            ON CONFLICT(novel_id,chapter) DO UPDATE SET pack_id=excluded.pack_id, binding=excluded.binding
            """;
        cmd.Parameters.AddWithValue("$id", binding.PackId.Length == 0 ? DBNull.Value : binding.PackId);
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$binding", JsonSerializer.Serialize(binding, Json.AuthorPackBinding));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("作者包不可用，请刷新。");
    }
}
