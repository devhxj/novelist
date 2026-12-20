using System.Text;
using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed partial class ReferenceMaterializationChapterSplitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RegisterMaterializationSourceSkipsLegacyExtractionAndIsReadyForChapterSplit()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("材料化来源登记", "", ""), CancellationToken.None);
        var sourcePath = CreateSourceFile(
            "materialization-source.txt",
            "第1章 开端\n" + new string('甲', 25_000) + "\n第2章 转折\n" + new string('乙', 25_000));
        var anchors = new SqliteReferenceAnchorService(options, novels);

        var anchor = await anchors.RegisterMaterializationSourceAsync(
            new CreateReferenceAnchorPayload(novel.Id, "材料化来源", null, sourcePath, "text", "user_provided"),
            CancellationToken.None);

        Assert.Equal(ReferenceAnchorBuildStates.Ready, anchor.Status);
        Assert.Equal(0, await CountAnchorRowsAsync(options, "reference_source_segments", anchor.AnchorId));
        Assert.Equal(0, await CountAnchorRowsAsync(options, "reference_materials", anchor.AnchorId));

        var preview = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 3);

        Assert.Equal(2, preview.ChapterCount);
    }

    [Fact]
    public async Task RegisterMaterializationSourceFromContentWritesAppDataFileAndRegisters()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("拖拽导入登记", "", ""), CancellationToken.None);
        var anchors = new SqliteReferenceAnchorService(options, novels);
        var content = "第1章 开端\n" + new string('丙', 12_000) + "\n第2章 结束\n" + new string('丁', 8_000);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content));

        var anchor = await anchors.RegisterMaterializationSourceFromContentAsync(
            new CreateReferenceAnchorFromContentPayload(novel.Id, "雨夜参考书", null, "拖拽的书.md", encoded),
            CancellationToken.None);

        // 内容被写入应用数据目录（服务端生成文件名），并按普通来源完成注册。
        Assert.Equal(ReferenceAnchorBuildStates.Ready, anchor.Status);
        Assert.True(File.Exists(anchor.SourcePath), "content registration must materialize a source file");
        Assert.EndsWith(".md", anchor.SourcePath, StringComparison.Ordinal);
        Assert.Contains("sources", anchor.SourcePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegisterMaterializationSourceFromContentRejectsUnsupportedExtensions()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("拖拽扩展名校验", "", ""), CancellationToken.None);
        var anchors = new SqliteReferenceAnchorService(options, novels);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("不应被接受的文件内容"));

        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await anchors.RegisterMaterializationSourceFromContentAsync(
                new CreateReferenceAnchorFromContentPayload(novel.Id, "非法扩展名", null, "书.pdf", encoded),
                CancellationToken.None));

        Assert.Contains(".txt or .md", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmChapterSplitMarksTheProfileStaleWhenTheSourceHashChanged()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("章节切分失效", "", ""), CancellationToken.None);
        var sourcePath = CreateSourceFile(
            "stale-split.txt",
            "第1章 开端\n\n雨声压住窗沿。\n\n第2章 转折\n\n门外响起第三次敲门。\n");
        var anchors = new SqliteReferenceAnchorService(options, novels);
        var anchor = await anchors.CreateAnchorAsync(
            new CreateReferenceAnchorPayload(novel.Id, "失效切分来源", null, sourcePath, "text", "user_provided"),
            CancellationToken.None);
        var service = new SqliteReferenceMaterializationService(options);
        var preview = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await File.WriteAllTextAsync(sourcePath, "第1章 新开端\n\n来源已经变更。\n");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.ConfirmChapterSplitAsync(
                new ConfirmReferenceChapterSplitPayload(novel.Id, anchor.AnchorId, preview.SplitProfileId),
                CancellationToken.None));

        Assert.Contains("changed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReferenceChapterSplitProfileStates.Stale, await ReadProfileStatusAsync(options, preview.SplitProfileId));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UpgradePreservesSavedBoundariesAndCanRetryAfterRollback(bool olderSchema, bool injectFailure)
    {
        const string book = "# 初见\n雨。\n# 归途\n雪。";
        var (service, request, _, _) = await SetupBookAsync(book, new IndexClient((_, _) => Submit("[1,3]")));
        var preview = await service.AnalyzeBookAsync(request, default);
        await using var connection = await OpenConnectionAsync(CreateOptions());
        await using var sql = connection.CreateCommand();
        sql.CommandText = """
            ALTER TABLE reference_chapter_split_profiles ADD COLUMN pattern_kind TEXT NOT NULL DEFAULT '';
            ALTER TABLE reference_chapter_split_profiles ADD COLUMN delimiter_template TEXT NOT NULL DEFAULT '';
            UPDATE reference_chapter_split_profiles SET split_mode = 'manual', delimiter_template = 'archived';
            """;
        await sql.ExecuteNonQueryAsync();
        if (olderSchema)
        {
            sql.CommandText = """
                ALTER TABLE reference_chapter_split_profiles ADD COLUMN sample_char_count INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE reference_chapter_split_profiles ADD COLUMN sample_hash TEXT NOT NULL DEFAULT '';
                ALTER TABLE reference_chapter_split_profiles ADD COLUMN pattern_json TEXT NOT NULL DEFAULT '{}';
                ALTER TABLE reference_chapter_split_profiles ADD COLUMN confidence REAL;
                UPDATE reference_chapter_split_profiles SET split_mode = 'auto', confidence = 0.75;
                """;
            await sql.ExecuteNonQueryAsync();
        }

        var latest = new GetLatestReferenceChapterSplitProfilePayload(request.NovelId, request.AnchorId);
        if (injectFailure)
        {
            sql.CommandText = "CREATE INDEX reject_upgrade ON reference_chapter_split_profiles(delimiter_template);";
            await sql.ExecuteNonQueryAsync();
            var error = await Assert.ThrowsAsync<SqliteException>(() =>
                service.GetLatestChapterSplitProfileAsync(latest, default).AsTask());
            Assert.Contains("reject_upgrade", error.Message);
            sql.CommandText = "SELECT pattern_kind FROM reference_chapter_split_profiles";
            Assert.Equal("", await sql.ExecuteScalarAsync());
            sql.CommandText = "DROP INDEX reject_upgrade;";
            await sql.ExecuteNonQueryAsync();
        }

        var restored = await service.GetLatestChapterSplitProfileAsync(latest, default);
        Assert.NotNull(restored);
        Assert.Equal(preview.SplitProfileId, restored.SplitProfileId);
        Assert.Equal("历史方案", Novelist.App.UI.Localization.NovelistDisplayLabels.SplitMode(restored.SplitMode));
        sql.CommandText = """
            SELECT COUNT(*) FROM pragma_table_info('reference_chapter_split_profiles')
            WHERE name IN ('pattern_kind', 'delimiter_template', 'sample_char_count', 'sample_hash', 'confidence', 'pattern_json');
            """;
        Assert.Equal(0L, await sql.ExecuteScalarAsync());
        Assert.Equal(preview.Boundaries, restored.Boundaries);
        var confirmed = await service.ConfirmChapterSplitAsync(
            new(request.NovelId, request.AnchorId, restored.SplitProfileId), default);
        Assert.Equal(ReferenceChapterSplitProfileStates.Confirmed, confirmed.Status);
        var indexed = await service.AnalyzeBookAsync(request, default);
        Assert.Equal(preview.Boundaries, indexed.Boundaries);
        Assert.Equal(indexed.SplitProfileId, (await service.GetLatestChapterSplitProfileAsync(latest, default))!.SplitProfileId);

        sql.CommandText = """
            SELECT name FROM sqlite_master WHERE type = 'table'
            AND name GLOB 'reference_chapter_split_profiles_backup_*';
            """;
        var backup = Assert.IsType<string>(await sql.ExecuteScalarAsync());
        sql.CommandText = $"SELECT delimiter_template FROM {backup} WHERE split_profile_id = $id";
        sql.Parameters.AddWithValue("$id", preview.SplitProfileId);
        Assert.Equal("archived", await sql.ExecuteScalarAsync());
        var manifest = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(connection.DataSource)!,
            "reference-schema-chapter-split-profiles-*.json"));
        Assert.Contains(backup, await File.ReadAllTextAsync(manifest));
        sql.CommandText = "PRAGMA foreign_key_check(reference_chapter_split_boundaries)";
        Assert.Null(await sql.ExecuteScalarAsync());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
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

    private string CreateSourceFile(string fileName, string content)
    {
        var directory = Path.Combine(_root, "sources");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private string CreateSourceFileWithBom(string fileName, string content)
    {
        var directory = Path.Combine(_root, "sources");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    private static async ValueTask InitializeAsync(AppInitializationOptions options)
    {
        var initialization = new FileSystemAppInitializationService(options);
        await initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
    }

    private static async ValueTask<int> CountBoundariesAsync(AppInitializationOptions options, string splitProfileId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM reference_chapter_split_boundaries WHERE split_profile_id = $split_profile_id;";
        command.Parameters.AddWithValue("$split_profile_id", splitProfileId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None));
    }

    private static async ValueTask<string> ReadProfileStatusAsync(AppInitializationOptions options, string splitProfileId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status FROM reference_chapter_split_profiles WHERE split_profile_id = $split_profile_id;";
        command.Parameters.AddWithValue("$split_profile_id", splitProfileId);
        return (string)(await command.ExecuteScalarAsync(CancellationToken.None)
            ?? throw new InvalidOperationException("Split profile was not persisted."));
    }

    private static async ValueTask<int> CountAnchorRowsAsync(AppInitializationOptions options, string tableName, long anchorId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {tableName} WHERE anchor_id = $anchor_id;";
        command.Parameters.AddWithValue("$anchor_id", anchorId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None));
    }

    private static async ValueTask<SqliteConnection> OpenConnectionAsync(AppInitializationOptions options)
    {
        var path = Path.Combine(options.DefaultDataDirectory, "reference-anchor", "index.sqlite");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(CancellationToken.None);
        return connection;
    }
}
