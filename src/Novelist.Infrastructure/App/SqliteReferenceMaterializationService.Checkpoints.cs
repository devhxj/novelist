using System.Globalization;
using Microsoft.Data.Sqlite;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class SqliteReferenceMaterializationService
{
    public async ValueTask<ChapterIndexResumeInfo?> GetResumeInfoAsync(
        long novelId, long anchorId, CancellationToken cancellationToken)
    {
        ValidateReferenceInput(novelId, anchorId);
        var path = await EnsureSchemaAsync(cancellationToken);
        await using var db = await OpenConnectionAsync(path, cancellationToken);
        var anchor = await ReadAnchorSourceAsync(db, novelId, anchorId, cancellationToken);
        if (anchor is null) return null;
        await using var query = db.CreateCommand();
        query.CommandText = """
            SELECT COUNT(*), window_count, model FROM reference_chapter_index_windows
            WHERE anchor_id = $id AND source_hash = $source
            GROUP BY config_hash, window_count, model LIMIT 1;
            """;
        query.Parameters.AddWithValue("$id", anchorId);
        query.Parameters.AddWithValue("$source", anchor.SourceHash);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)) : null;
    }

    private sealed class ChapterIndexStore(string database, ReferenceChapterIndexRequest request)
        : IChapterIndexCheckpoints, IDisposable
    {
        // The OS releases the file handle on process exit. Never hold a database write lock across model calls.
        private readonly FileStream _lease = AcquireLease(database, request.AnchorId);
        private string _key = "";
        private string _model = "";
        private int _total;

        private static FileStream AcquireLease(string path, long anchorId)
        {
            try
            {
                return new FileStream($"{path}.split-{anchorId}.lock", FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException("无法锁定参考书，请检查是否已有拆章任务正在运行。", ex);
            }
        }

        public void Dispose() => _lease.Dispose();

        public async ValueTask<IReadOnlyDictionary<ChapterIndexWindow, int[]>> LoadAsync(
            string version, string provider, string model, string reasoning, int total, CancellationToken cancellationToken)
        {
            _model = provider + "/" + model;
            _total = total;
            _key = HashText(string.Join("\n", version, request.Mode, request.SourceHash, HashText(provider),
                HashText(model), HashText(reasoning), total.ToString(CultureInfo.InvariantCulture)));
            await using var db = await OpenConnectionAsync(database, cancellationToken);
            await using var prune = db.CreateCommand();
            prune.CommandText = """
                DELETE FROM reference_chapter_index_windows
                WHERE anchor_id = $id AND ($restart OR config_hash <> $config OR source_hash <> $source);
                """;
            prune.Parameters.AddWithValue("$id", request.AnchorId);
            prune.Parameters.AddWithValue("$config", _key);
            prune.Parameters.AddWithValue("$source", request.SourceHash);
            prune.Parameters.AddWithValue("$restart", request.Restart);
            await prune.ExecuteNonQueryAsync(cancellationToken);

            var result = new Dictionary<ChapterIndexWindow, int[]>();
            await using var query = db.CreateCommand();
            query.CommandText = """
                SELECT first_line, last_line, headings, checksum FROM reference_chapter_index_windows
                WHERE anchor_id = $id AND config_hash = $key AND window_count = $total
                  AND first_line BETWEEN 1 AND 2147483647 AND last_line BETWEEN first_line AND 2147483647
                  AND length(headings) <= 4224 LIMIT 512;
                """;
            query.Parameters.AddWithValue("$id", request.AnchorId);
            query.Parameters.AddWithValue("$key", _key);
            query.Parameters.AddWithValue("$total", total);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var window = new ChapterIndexWindow(reader.GetInt32(0), reader.GetInt32(1));
                var raw = reader.GetString(2);
                if (reader.GetString(3) != Checksum(window, raw)) continue;
                var fields = raw.Length == 0 ? [] : raw.Split(',');
                if (fields.Length > 384) continue;
                var lines = new int[fields.Length];
                var i = 0;
                while (i < fields.Length && int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out lines[i])) i++;
                if (i == fields.Length) result[window] = lines;
            }
            return result;
        }

        private string Checksum(ChapterIndexWindow window, string raw) =>
            HashText(FormattableString.Invariant($"{request.AnchorId}:{_key}:{window.First}:{window.Last}:{raw}"));

        public async ValueTask SaveAsync(ChapterIndexWindow window, int[] lines, CancellationToken cancellationToken)
        {
            var raw = string.Join(",", lines.Select(i => i.ToString(CultureInfo.InvariantCulture)));
            await using var db = await OpenConnectionAsync(database, cancellationToken);
            await using var command = db.CreateCommand();
            command.CommandText = """
                INSERT OR REPLACE INTO reference_chapter_index_windows
                    (anchor_id, source_hash, config_hash, model, window_count, first_line, last_line, headings, checksum)
                SELECT anchor_id, $source, $key, $model, $total, $first, $last, $raw, $check
                FROM reference_anchors WHERE anchor_id = $id AND source_file_hash = $source;
                """;
            command.Parameters.AddWithValue("$id", request.AnchorId);
            command.Parameters.AddWithValue("$source", request.SourceHash);
            command.Parameters.AddWithValue("$key", _key);
            command.Parameters.AddWithValue("$model", _model);
            command.Parameters.AddWithValue("$total", _total);
            command.Parameters.AddWithValue("$first", window.First);
            command.Parameters.AddWithValue("$last", window.Last);
            command.Parameters.AddWithValue("$raw", raw);
            command.Parameters.AddWithValue("$check", Checksum(window, raw));
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("参考书已更新或移除，请刷新后重新拆章。");
        }

        public async ValueTask ClearInvalidAsync(CancellationToken cancellationToken)
        {
            await using var db = await OpenConnectionAsync(database, cancellationToken);
            await ClearAsync(db, null, cancellationToken);
        }

        public async ValueTask ClearAsync(SqliteConnection db, SqliteTransaction? transaction, CancellationToken cancellationToken)
        {
            if (!string.Equals(db.DataSource, database, StringComparison.Ordinal))
                throw new InvalidOperationException("工作区已切换，请重新打开参考书。");
            await using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM reference_chapter_index_windows WHERE anchor_id = $id AND config_hash = $key;";
            command.Parameters.AddWithValue("$id", request.AnchorId);
            command.Parameters.AddWithValue("$key", _key);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
