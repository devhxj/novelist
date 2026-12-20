using System.Globalization;
using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Core.Bridge;

namespace Novelist.Core.App;

public sealed class ToolApprovalCoordinator : IApprovalCoordinator
{
    private const int MaxIdentifierLength = 512;
    private const int MaxNameLength = 128;
    private const int MaxFeedbackLength = 4_000;
    private readonly object _sync = new();
    private readonly Dictionary<Guid, PendingApproval> _pending = [];
    private readonly IBridgeEventSink _events;
    private readonly TimeProvider _timeProvider;
    private readonly IAppSettingsService? _settings;

    public ToolApprovalCoordinator(
        IBridgeEventSink events,
        TimeProvider? timeProvider = null,
        IAppSettingsService? settings = null)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _settings = settings;
    }

    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _pending.Count;
            }
        }
    }

    public async ValueTask<ToolApprovalResultPayload> RequestApprovalAsync(
        ToolApprovalRequestPayload request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = NormalizeRequest(request);

        // W1-03：仅当后端当前配置 ApprovalMode == "auto" 且为非破坏性 file_edit 时自动批准；
        // 破坏性 delete_record（ApprovalType == "delete"）任何模式下均强制人工确认。
        if (await ShouldAutoApproveAsync(normalized, cancellationToken))
        {
            await EmitAutoApprovedAsync(normalized, cancellationToken);
            return new ToolApprovalResultPayload(
                normalized.ToolId,
                Approved: true,
                Feedback: string.Empty);
        }

        var pending = new PendingApproval(normalized);
        var approvalId = Guid.NewGuid();

        lock (_sync)
        {
            if (_pending.Values.Any(item => item.Request.SessionId == normalized.SessionId &&
                item.Request.ToolId == normalized.ToolId))
            {
                throw new InvalidOperationException($"Approval request '{normalized.ToolId}' is already pending.");
            }

            _pending.Add(approvalId, pending);
        }

        try
        {
            await EmitAwaitingApprovalAsync(normalized, approvalId, cancellationToken);
            return await pending.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            pending.TryCancel();
            throw;
        }
        finally
        {
            lock (_sync) _pending.Remove(approvalId);
        }
    }

    public ValueTask<bool> CompleteAsync(
        ToolApprovalDecisionPayload decision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = NormalizeDecision(decision);
        var pending = RemovePending(normalized.ToolId, normalized.ApprovalId);
        if (pending is null)
        {
            return ValueTask.FromResult(false);
        }

        pending.TryComplete(new ToolApprovalResultPayload(
            normalized.ToolId,
            normalized.Approved,
            normalized.Feedback));
        return ValueTask.FromResult(true);
    }

    public ValueTask<bool> CancelToolAsync(
        string toolId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedToolId = NormalizeRequiredText(toolId, nameof(toolId), MaxIdentifierLength);
        var pending = RemovePending(normalizedToolId);
        if (pending is null)
        {
            return ValueTask.FromResult(false);
        }

        pending.TryCancel();
        return ValueTask.FromResult(true);
    }

    public ValueTask<int> CancelSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedSessionId = NormalizeRequiredText(sessionId, nameof(sessionId), MaxIdentifierLength);
        List<PendingApproval> cancelled = [];

        lock (_sync)
        {
            var toolIds = _pending
                .Where(item => string.Equals(item.Value.Request.SessionId, normalizedSessionId, StringComparison.Ordinal))
                .Select(item => item.Key)
                .ToArray();

            foreach (var toolId in toolIds)
            {
                cancelled.Add(_pending[toolId]);
                _pending.Remove(toolId);
            }
        }

        foreach (var pending in cancelled)
        {
            pending.TryCancel();
        }

        return ValueTask.FromResult(cancelled.Count);
    }

    private async ValueTask<bool> ShouldAutoApproveAsync(
        ToolApprovalRequestPayload request,
        CancellationToken cancellationToken)
    {
        if (_settings is null ||
            !string.Equals(request.ApprovalType, "file_edit", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var settings = await _settings.GetSettingsAsync(cancellationToken);
            return string.Equals(settings.ApprovalMode, "auto", StringComparison.OrdinalIgnoreCase);
        }
        catch (AppNotInitializedException)
        {
            return false;
        }
    }

    private async ValueTask EmitAutoApprovedAsync(
        ToolApprovalRequestPayload request,
        CancellationToken cancellationToken)
    {
        await _events.EmitAsync(
            $"agent:{request.TurnId.ToString(CultureInfo.InvariantCulture)}",
            new AgentEventPayload
            {
                SessionId = request.SessionId,
                TurnId = request.TurnId,
                Type = 3,
                ToolName = request.ToolName,
                ToolId = request.ToolId,
                Phase = "auto_approved",
                DisplayText = $"已自动批准：{request.DisplayText}",
                ActivityKind = request.ActivityKind,
                Metadata = new Dictionary<string, object?>
                {
                    ["approval_type"] = request.ApprovalType,
                    ["payload"] = request.Payload,
                    ["auto_approved"] = true
                },
                Timestamp = _timeProvider.GetUtcNow()
            },
            cancellationToken);
    }

    private async ValueTask EmitAwaitingApprovalAsync(
        ToolApprovalRequestPayload request,
        Guid approvalId,
        CancellationToken cancellationToken)
    {
        await _events.EmitAsync(
            $"agent:{request.TurnId.ToString(CultureInfo.InvariantCulture)}",
            new AgentEventPayload
            {
                SessionId = request.SessionId,
                ApprovalId = approvalId,
                TurnId = request.TurnId,
                Type = 3,
                ToolName = request.ToolName,
                ToolId = request.ToolId,
                Phase = "awaiting_approval",
                DisplayText = request.DisplayText,
                ActivityKind = request.ActivityKind,
                Metadata = new Dictionary<string, object?>
                {
                    ["approval_type"] = request.ApprovalType,
                    ["payload"] = request.Payload
                },
                Timestamp = _timeProvider.GetUtcNow()
            },
            cancellationToken);
    }

    private PendingApproval? RemovePending(string toolId, Guid? approvalId = null)
    {
        lock (_sync)
        {
            // The legacy bridge only knows the model's tool id. Never guess between concurrent sessions.
            if (!approvalId.HasValue)
            {
                foreach (var (key, item) in _pending)
                {
                    if (item.Request.ToolId != toolId) continue;
                    if (approvalId.HasValue) return null;
                    approvalId = key;
                }
            }
            if (approvalId is not { } id || !_pending.TryGetValue(id, out var pending) ||
                pending.Request.ToolId != toolId) return null;
            _pending.Remove(id);
            return pending;
        }
    }

    private static JsonElement CreateEmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    private static ToolApprovalRequestPayload NormalizeRequest(ToolApprovalRequestPayload request)
    {
        if (request.TurnId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.TurnId, "Turn id must be positive.");
        }

        var payload = request.Payload.ValueKind == JsonValueKind.Undefined
            ? CreateEmptyObject()
            : request.Payload.Clone();

        return request with
        {
            SessionId = NormalizeRequiredText(request.SessionId, nameof(request.SessionId), MaxIdentifierLength),
            ToolId = NormalizeRequiredText(request.ToolId, nameof(request.ToolId), MaxIdentifierLength),
            ToolName = NormalizeRequiredText(request.ToolName, nameof(request.ToolName), MaxNameLength),
            ApprovalType = NormalizeRequiredText(request.ApprovalType, nameof(request.ApprovalType), MaxNameLength),
            Payload = payload,
            DisplayText = NormalizeRequiredText(request.DisplayText, nameof(request.DisplayText), MaxIdentifierLength),
            ActivityKind = NormalizeOptionalText(request.ActivityKind, nameof(request.ActivityKind), MaxNameLength)
        };
    }

    private static ToolApprovalDecisionPayload NormalizeDecision(ToolApprovalDecisionPayload decision)
    {
        return decision with
        {
            ToolId = NormalizeRequiredText(decision.ToolId, nameof(decision.ToolId), MaxIdentifierLength),
            Feedback = NormalizeOptionalText(decision.Feedback, nameof(decision.Feedback), MaxFeedbackLength)
        };
    }

    private static string NormalizeRequiredText(string? value, string name, int maxLength)
    {
        var normalized = NormalizeOptionalText(value, name, maxLength);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("Value must be a non-empty string.", name);
        }

        return normalized;
    }

    private static string NormalizeOptionalText(string? value, string name, int maxLength)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (normalized.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(name, normalized.Length, $"Value must be at most {maxLength} characters.");
        }

        if (normalized.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
        {
            throw new ArgumentException("Value must not contain unsupported control characters.", name);
        }

        return normalized;
    }

    internal sealed class PendingApproval
    {
        private readonly TaskCompletionSource<ToolApprovalResultPayload> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PendingApproval(ToolApprovalRequestPayload request)
        {
            Request = request;
        }

        public ToolApprovalRequestPayload Request { get; }

        public Task<ToolApprovalResultPayload> Task => _completion.Task;

        public bool TryComplete(ToolApprovalResultPayload result)
        {
            return _completion.TrySetResult(result);
        }

        public bool TryCancel()
        {
            return _completion.TrySetCanceled();
        }
    }
}
