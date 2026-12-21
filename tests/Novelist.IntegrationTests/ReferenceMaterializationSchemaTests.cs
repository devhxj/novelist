using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class ReferenceMaterializationSchemaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CreateRunTablesAndIndexes()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options);
        await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);

        var tables = await ReadNamesAsync(options, "table");
        Assert.Contains("reference_materialization_runs", tables);
        Assert.Contains("reference_materialization_chapter_progress", tables);
        Assert.Contains("reference_material_candidates", tables);
        Assert.Contains("reference_material_candidate_nodes", tables);
        Assert.Contains("reference_anchor_materialization_state", tables);

        var runIndexes = await ReadIndexesAsync(options, "reference_materialization_runs");
        Assert.Contains("ux_reference_materialization_runs_generation", runIndexes);
        Assert.Contains("idx_reference_materialization_runs_anchor_status", runIndexes);
        var candidateIndexes = await ReadIndexesAsync(options, "reference_material_candidates");
        Assert.Contains("ux_reference_material_candidates_run_key", candidateIndexes);
    }

    [Fact]
    public async Task FlexibleBatchesRequireUniqueGenerations()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);

        await InsertRunAsync(options, anchor.AnchorId, profile.SplitProfileId, "run-1", "generation-1", 1);
        // 批大小由服务层校验，数据库不再限定可选值。
        await InsertRunAsync(options, anchor.AnchorId, profile.SplitProfileId, "run-custom", "generation-custom", 7);

        var duplicateGeneration = await Assert.ThrowsAsync<SqliteException>(() =>
            InsertRunAsync(options, anchor.AnchorId, profile.SplitProfileId, "run-duplicate", "generation-1", 1).AsTask());
        Assert.Equal(19, duplicateGeneration.SqliteErrorCode);
    }

    [Theory]
    [InlineData("5, 10")]
    [InlineData("1, 5, 10")]
    public async Task RemoveLegacyBatchCheck(string allowed)
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await using var db = await OpenConnectionAsync(options);
        await using var command = db.CreateCommand();

        // 在空表上还原两种旧约束，后续通过真实的升级入口验证备份和回填。
        command.CommandText = "SELECT sql FROM sqlite_master WHERE name='reference_materialization_runs'";
        var schema = Assert.IsType<string>(await command.ExecuteScalarAsync());
        const string column = "chapter_batch_size INTEGER NOT NULL";
        Assert.Contains(column, schema);
        command.CommandText = "DROP TABLE reference_materialization_runs; " +
            schema.Replace(column, $"{column} CHECK(chapter_batch_size IN ({allowed}))", StringComparison.Ordinal);
        await command.ExecuteNonQueryAsync();
        await InsertRunAsync(options, anchor.AnchorId, profile.SplitProfileId, "old", "g1", 5);

        await ReferenceCorpusSchemaProvisioner.EnsureCoreTablesAsync(db, default);
        await ReferenceCorpusSchemaProvisioner.EnsureCoreTablesAsync(db, default);
        await InsertRunAsync(options, anchor.AnchorId, profile.SplitProfileId, "new", "g2", 4);

        var tables = await ReadNamesAsync(options, "table");
        var backup = Assert.Single(tables, table => table.StartsWith("reference_materialization_runs_legacy_", StringComparison.Ordinal));
        foreach (var table in new[] { backup, "reference_materialization_runs" })
        {
            command.CommandText = $"SELECT chapter_batch_size FROM {table} WHERE run_id='old'";
            Assert.Equal(5L, await command.ExecuteScalarAsync());
        }

        var directory = Path.GetDirectoryName(db.DataSource)!;
        var manifest = Assert.Single(Directory.GetFiles(directory, "reference-schema-runs-rebuild-*.json"));
        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(manifest));
        Assert.Equal(backup, json.RootElement.GetProperty("BackupTable").GetString());
        Assert.Contains("Removed the legacy chapter_batch_size CHECK", json.RootElement.GetProperty("Reason").GetString());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async ValueTask<ReferenceAnchorPayload> CreateAnchorAsync(AppInitializationOptions options)
    {
        await new FileSystemAppInitializationService(options).InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("材料化 schema", "", ""), CancellationToken.None);
        var sourceDirectory = Path.Combine(_root, "sources");
        Directory.CreateDirectory(sourceDirectory);
        var sourcePath = Path.Combine(sourceDirectory, "schema.md");
        await File.WriteAllTextAsync(sourcePath, "# 第一章\n\n雨声压住窗沿。\n\n# 第二章\n\n门外响起第三次敲门。\n");
        var anchors = new SqliteReferenceAnchorService(options, novels);
        return await anchors.CreateAnchorAsync(
            new CreateReferenceAnchorPayload(novel.Id, "schema 来源", null, sourcePath, "markdown", "user_provided"),
            CancellationToken.None);
    }

    private static async ValueTask InsertRunAsync(
        AppInitializationOptions options,
        long anchorId,
        string profileId,
        string runId,
        string generationId,
        int chapterBatchSize)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO reference_materialization_runs (
              run_id, anchor_id, split_profile_id, generation_id, policy_version, candidate_version, qualifier_version,
              model_provider, model_id, embedding_provider, embedding_model_id, embedding_dimensions,
              status, chapter_batch_size, total_chapters, total_chapter_batches, started_at)
            VALUES (
              $run_id, $anchor_id, $split_profile_id, $generation_id, 'policy-v1', 'candidate-v1', 'qualifier-v1',
              'provider', 'model', 'embedding-provider', 'embedding-model', 8,
              'queued', $chapter_batch_size, 2, 1, '2026-07-12T00:00:00.0000000Z');
            """;
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$anchor_id", anchorId);
        command.Parameters.AddWithValue("$split_profile_id", profileId);
        command.Parameters.AddWithValue("$generation_id", generationId);
        command.Parameters.AddWithValue("$chapter_batch_size", chapterBatchSize);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private static async ValueTask<IReadOnlySet<string>> ReadNamesAsync(AppInitializationOptions options, string type)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = $type ORDER BY name;";
        command.Parameters.AddWithValue("$type", type);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(CancellationToken.None))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async ValueTask<IReadOnlySet<string>> ReadIndexesAsync(AppInitializationOptions options, string tableName)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA index_list({tableName});";
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(CancellationToken.None))
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }

    private static async ValueTask<SqliteConnection> OpenConnectionAsync(AppInitializationOptions options)
    {
        var path = Path.Combine(options.DefaultDataDirectory, "reference-anchor", "index.sqlite");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(CancellationToken.None);
        return connection;
    }

    private AppInitializationOptions CreateOptions()
    {
        return new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(_root, "config"),
            DefaultDataDirectory = Path.Combine(_root, "data"),
            EnableLegacyMigration = false
        };
    }

}
