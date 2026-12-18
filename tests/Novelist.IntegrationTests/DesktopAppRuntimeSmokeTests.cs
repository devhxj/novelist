using Microsoft.Data.Sqlite;
using Novelist.App.Desktop;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class DesktopAppRuntimeSmokeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DesktopRuntimeStartsAndStopsBackgroundWorkersWithInitialization()
    {
        var options = CreateOptions();
        var runtime = DesktopAppRuntime.Create(options);
        var disposed = false;

        try
        {
            Assert.False(runtime.TechniqueVectorMaintenanceLoop.IsRunning);
            Assert.False(runtime.MaterializationWorker.IsRunning);

            await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

            Assert.True(runtime.TechniqueVectorMaintenanceLoop.IsRunning);
            Assert.True(runtime.MaterializationWorker.IsRunning);

            await runtime.DisposeAsync();
            disposed = true;
            Assert.False(runtime.TechniqueVectorMaintenanceLoop.IsRunning);
            Assert.False(runtime.MaterializationWorker.IsRunning);
        }
        finally
        {
            if (!disposed)
            {
                await runtime.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task DesktopRuntimeRunsReferenceWorkflowDirectlyWithoutSavingChapterContent()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);

        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("桌面参考烟测", string.Empty, "悬疑"),
            CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novel.Id, "第一章"),
            CancellationToken.None);
        var sourcePath = CreateSourceFile(
            "desktop-reference.md",
            """
            # 第一章

            雨声压低了整条街的呼吸。

            林岚没有回答，喉咙却发紧。
            """);

        await runtime.Planning.UpdateChapterPlanAsync(
            novel.Id,
            new UpdateChapterPlanPayload("next", "林岚在雨夜门口压住情绪，确认线索后决定行动。"),
            CancellationToken.None);

        var anchor = await runtime.ReferenceAnchors.CreateAnchorAsync(
            new CreateReferenceAnchorPayload(
                novel.Id,
                "雨夜参考",
                null,
                sourcePath,
                "markdown",
                "user_provided"),
            CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(anchor.SourceFileHash));

        var buildStatus = await runtime.ReferenceAnchors.GetBuildStatusAsync(novel.Id, anchor.AnchorId, CancellationToken.None);
        Assert.NotNull(buildStatus);
        Assert.Equal("ready", buildStatus.Status);
        Assert.True(buildStatus.SourceSegmentCount >= 3);
        Assert.True(buildStatus.MaterialCount >= 2);

        var materials = await runtime.ReferenceAnchors.SearchMaterialsAsync(
            new SearchReferenceMaterialsPayload(
                novel.Id,
                [],
                "雨声",
                ["sentence"],
                [],
                [],
                [],
                [],
                1,
                10),
            CancellationToken.None);

        Assert.NotEmpty(materials.Items);
        var material = materials.Items[0];
        Assert.Equal(anchor.AnchorId, material.AnchorId);
        Assert.False(string.IsNullOrWhiteSpace(material.SourceSegmentId));
        Assert.False(string.IsNullOrWhiteSpace(material.SourceHash));

        var chapterContent = await runtime.Chapters.GetContentAsync(novel.Id, chapter.FilePath, CancellationToken.None);
        Assert.Equal(string.Empty, chapterContent);
    }

    [Fact]
    public async Task DesktopRuntimeBuildsStyleProfileWithoutDefaultLlmAnalyzerProvider()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);

        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("桌面风格画像 no llm", string.Empty, "悬疑"),
            CancellationToken.None);
        var sourcePath = CreateSourceFile(
            "desktop-style-reference.md",
            """
            # 第一章

            她说：“先别开门。”

            雨声已经压住了脚步，门外忽然安静下来？
            """);

        var anchor = await runtime.ReferenceAnchors.CreateAnchorAsync(
            new CreateReferenceAnchorPayload(
                novel.Id,
                "桌面风格参考",
                null,
                sourcePath,
                "markdown",
                "user_provided"),
            CancellationToken.None);

        var profile = await runtime.ReferenceStyleProfiles.BuildStyleProfileAsync(
            new BuildReferenceStyleProfilePayload(
                novel.Id,
                "默认无模型画像",
                string.Empty,
                [anchor.AnchorId],
                ["user_provided"],
                [ReferenceSourceTrustLevels.UserVerified]),
            CancellationToken.None);

        Assert.Equal(ReferenceStyleAnalyzerSources.DeterministicBaseline, profile.AnalyzerSource);
        Assert.Equal(ReferenceStyleAnalyzerVersions.DeterministicV1, profile.AnalyzerVersion);
        Assert.DoesNotContain(
            profile.EvidenceSpans,
            evidence => string.Equals(
                evidence.AnalyzerSource,
                ReferenceStyleAnalyzerSources.LlmAssisted,
                StringComparison.Ordinal));

        var runs = await ReadStyleAnalysisRunsAsync(options, profile.ProfileId);
        var run = Assert.Single(runs);
        Assert.Equal(ReferenceStyleAnalyzerSources.DeterministicBaseline, run.AnalyzerSource);
        Assert.Equal("completed", run.Status);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    private AppInitializationOptions CreateOptions() => new()
    {
        ConfigDirectory = Path.Combine(_root, "config"),
        DefaultDataDirectory = Path.Combine(_root, "data")
    };

    private string CreateSourceFile(string fileName, string content)
    {
        var sourceDirectory = Path.Combine(_root, "sources");
        Directory.CreateDirectory(sourceDirectory);
        var path = Path.Combine(sourceDirectory, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    private static async ValueTask<IReadOnlyList<PersistedStyleAnalysisRun>> ReadStyleAnalysisRunsAsync(
        AppInitializationOptions options,
        long profileId)
    {
        var databasePath = Path.Combine(options.DefaultDataDirectory, "reference-anchor", "index.sqlite");
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT analyzer_source, status
            FROM reference_style_analysis_runs
            WHERE profile_id = $profile_id
            ORDER BY created_at ASC, run_id ASC;
            """;
        command.Parameters.AddWithValue("$profile_id", profileId);

        var rows = new List<PersistedStyleAnalysisRun>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new PersistedStyleAnalysisRun(
                reader.GetString(0),
                reader.GetString(1)));
        }

        return rows;
    }

    private sealed record PersistedStyleAnalysisRun(string AnalyzerSource, string Status);
}
