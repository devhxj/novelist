using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Tests;

public sealed class Wave1ApprovalModeTests
{
    [Fact]
    public async Task AutoApprovalModeAutoApprovesFileEditAndEmitsAutoApprovedEvent()
    {
        var events = new RecordingEventSink();
        var settings = new StubSettingsService("auto");
        var coordinator = new ToolApprovalCoordinator(events, settings: settings);

        var result = await coordinator.RequestApprovalAsync(
            new ToolApprovalRequestPayload(
                SessionId: "sess-1",
                TurnId: 1,
                ToolId: "tool-edit-1",
                ToolName: "edit",
                ApprovalType: "file_edit",
                Payload: JsonSerializer.SerializeToElement(new { path = "chapters/001.md" }),
                DisplayText: "等待确认写入第1章",
                ActivityKind: "file_edit"),
            CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal(0, coordinator.PendingCount);
        var ev = Assert.Single(events.Events);
        Assert.Equal("agent:1", ev.EventName);
        var payload = Assert.IsType<AgentEventPayload>(ev.Payload);
        Assert.Equal("auto_approved", payload.Phase);
    }

    [Fact]
    public async Task AutoApprovalModeStillRequiresManualApprovalForDeleteRecord()
    {
        var events = new RecordingEventSink();
        var settings = new StubSettingsService("auto");
        var coordinator = new ToolApprovalCoordinator(events, settings: settings);

        var requestTask = coordinator.RequestApprovalAsync(
            new ToolApprovalRequestPayload(
                SessionId: "sess-1",
                TurnId: 2,
                ToolId: "tool-del-1",
                ToolName: "delete_record",
                ApprovalType: "delete",
                Payload: JsonSerializer.SerializeToElement(new { table = "characters", id = 5 }),
                DisplayText: "等待确认删除角色",
                ActivityKind: "delete"),
            CancellationToken.None).AsTask();

        Assert.Equal(1, coordinator.PendingCount);
        var ev = Assert.Single(events.Events);
        var payload = Assert.IsType<AgentEventPayload>(ev.Payload);
        Assert.Equal("awaiting_approval", payload.Phase);

        var completed = await coordinator.CompleteAsync(
            new ToolApprovalDecisionPayload("tool-del-1", false, "误操作"),
            CancellationToken.None);
        Assert.True(completed);

        var result = await requestTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result.Approved);
        Assert.Equal("误操作", result.Feedback);
    }

    [Fact]
    public async Task ManualApprovalModeBlocksFileEditUntilUserApproves()
    {
        var events = new RecordingEventSink();
        var settings = new StubSettingsService("manual");
        var coordinator = new ToolApprovalCoordinator(events, settings: settings);

        var requestTask = coordinator.RequestApprovalAsync(
            new ToolApprovalRequestPayload(
                SessionId: "sess-1",
                TurnId: 3,
                ToolId: "tool-edit-2",
                ToolName: "edit",
                ApprovalType: "file_edit",
                Payload: JsonSerializer.SerializeToElement(new { path = "outlines/001.md" }),
                DisplayText: "等待确认写入第1章大纲",
                ActivityKind: "file_edit"),
            CancellationToken.None).AsTask();

        Assert.Equal(1, coordinator.PendingCount);
        await coordinator.CompleteAsync(new ToolApprovalDecisionPayload("tool-edit-2", true, string.Empty), CancellationToken.None);
        var result = await requestTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Approved);
    }

    private sealed class RecordingEventSink : IBridgeEventSink
    {
        public List<(string EventName, object? Payload)> Events { get; } = [];

        public ValueTask EmitAsync(string eventName, object? payload, CancellationToken cancellationToken)
        {
            Events.Add((eventName, payload));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubSettingsService(string approvalMode) : IAppSettingsService
    {
        public ValueTask<AppSettingsPayload> GetSettingsAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(new AppSettingsPayload(1, 0, string.Empty, "medium", approvalMode, 380, string.Empty, string.Empty));

        public ValueTask SaveSettingsAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetLastNovelAsync(long novelId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetSelectedModelAsync(string selectedModelKey, string reasoningEffort, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetReasoningEffortAsync(string reasoningEffort, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetApprovalModeAsync(string mode, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetChatPanelWidthAsync(int width, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetLastSessionAsync(string sessionId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SaveUserNameAsync(string userName, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SaveAvatarAsync(byte[] data, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
