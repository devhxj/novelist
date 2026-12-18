using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Core.Diagnostics;

namespace Novelist.Infrastructure.App;

public sealed class ReferenceCorpusTechniqueVectorMaintenanceLoop : IAsyncDisposable
{
 private readonly IReferenceCorpusService _service;
 private readonly string _workerId;
 private readonly TimeSpan _idleDelay;
 private readonly SemaphoreSlim _gate = new(1, 1);
 private readonly SemaphoreSlim _wakeup = new(0, 1);
 private CancellationTokenSource? _cancellation;
 private Task? _loop;
 private bool _disposed;
 // U7：持久性错误（磁盘满/schema 不匹配/sqlite-vec 缺失）曾以裸 catch 变成无声无限重试。
 // 现在每次错误都留痕，但相同错误按固定间隔采样上报，避免 desktop.log 被无限刷大。
 private string? _lastErrorKey;
 private DateTimeOffset _lastErrorLoggedAt;

 public ReferenceCorpusTechniqueVectorMaintenanceLoop(
 IReferenceCorpusService service,
 string? workerId = null,
 TimeSpan? idleDelay = null)
 {
 _service = service ?? throw new ArgumentNullException(nameof(service));
 _workerId = string.IsNullOrWhiteSpace(workerId)
 ? $"m3-vector-worker:{Environment.ProcessId}:{Guid.NewGuid():N}"
 : workerId.Trim();
 _idleDelay = idleDelay ?? TimeSpan.FromSeconds(60);
 if (_idleDelay <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idleDelay));
 }

 public bool IsRunning => _loop is { IsCompleted: false };

 public void NotifyWorkAvailable()
 {
 if (_disposed) return;
 try
 {
 if (_wakeup.CurrentCount == 0) _wakeup.Release();
 }
 catch (SemaphoreFullException)
 {
 }
 catch (ObjectDisposedException)
 {
 }
 }

 public async ValueTask StartAsync(CancellationToken cancellationToken = default)
 {
 await _gate.WaitAsync(cancellationToken);
 try
 {
 if (_loop is { IsCompleted: false }) return;
 _cancellation?.Dispose();
 _cancellation = new CancellationTokenSource();
 _loop = RunAsync(_cancellation.Token);
 }
 finally
 {
 _gate.Release();
 }
 }

 public async ValueTask StopAsync(CancellationToken cancellationToken = default)
 {
 Task? loop;
 await _gate.WaitAsync(cancellationToken);
 try
 {
 if (_loop is null) return;
 _cancellation!.Cancel();
 loop = _loop;
 }
 finally
 {
 _gate.Release();
 }
 await loop.WaitAsync(cancellationToken);
 await _gate.WaitAsync(cancellationToken);
 try
 {
 if (!ReferenceEquals(_loop, loop)) return;
 _loop = null;
 _cancellation?.Dispose();
 _cancellation = null;
 }
 finally
 {
 _gate.Release();
 }
 }

 private async Task RunAsync(CancellationToken cancellationToken)
 {
 var consecutiveErrors = 0;
 while (!cancellationToken.IsCancellationRequested)
 {
 try
 {
 var result = await _service.PumpTechniqueVectorMaintenanceAsync(
 new PumpReferenceCorpusTechniqueVectorMaintenancePayload(_workerId, 120),
 cancellationToken);
 consecutiveErrors = 0;
 if (!result.Processed) await _wakeup.WaitAsync(_idleDelay, cancellationToken);
 }
 catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
 {
 break;
 }
 catch (Exception ex)
 {
 consecutiveErrors++;
 LogMaintenanceFailure(ex);
 var backoffSeconds = Math.Min(300, Math.Max(1, (int)_idleDelay.TotalSeconds) * (1 << Math.Min(consecutiveErrors - 1, 4)));
 var delay = _idleDelay < TimeSpan.FromSeconds(1)
 ? _idleDelay
 : TimeSpan.FromSeconds(backoffSeconds);
 try
 {
 await _wakeup.WaitAsync(delay, cancellationToken);
 }
 catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
 {
 break;
 }
 }
 }
 }

 private void LogMaintenanceFailure(Exception exception)
 {
 var key = $"{exception.GetType().FullName}:{exception.Message}";
 var now = DateTimeOffset.UtcNow;
 var keyChanged = !string.Equals(_lastErrorKey, key, StringComparison.Ordinal);
 // 首次出现、错误内容变化、或距上次上报超过 10 分钟（作为"仍在失败"的心跳）时记录。
 if (!keyChanged && now - _lastErrorLoggedAt < TimeSpan.FromMinutes(10))
 {
 return;
 }

 _lastErrorKey = key;
 _lastErrorLoggedAt = now;
 AppLog.Error($"Technique vector maintenance pump failed (worker '{_workerId}'); vector index may be stale.", exception);
 }

 public async ValueTask DisposeAsync()
 {
 _disposed = true;
 await StopAsync();
 _gate.Dispose();
 _wakeup.Dispose();
 }
}
