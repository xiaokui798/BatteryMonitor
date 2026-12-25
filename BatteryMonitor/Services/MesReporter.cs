using System.Text;
using System.Text.Json;
using BatteryMonitor.Models;

namespace BatteryMonitor.Services;

/// <summary>
/// 阶段 4：MES 断网补传与 cmdId/ACK 闭环服务
/// 1. 定时从 SQLite mes_outbox 取待发送记录 POST 到 /api/telemetry（成功才标记 sent，断网保留重传）
/// 2. 从响应里提取 pendingCmd，带 cmdId 幂等去重后执行 0x06 写回 PLC
/// 3. 执行完成后 POST /api/command/ack 回传执行结果（ACKED / FAILED），形成云边闭环
/// </summary>
public sealed class MesReporter : IDisposable
{
    private readonly SqliteStorage _storage;
    private readonly Func<int, ChannelCollector?> _findCollector;
    private readonly Action<string> _log;
    private readonly HttpClient _http;
    private readonly HashSet<long> _processedCmdIds = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public string BaseUrl { get; private set; } = "http://127.0.0.1:8080";
    public bool IsRunning => _loopTask is { IsCompleted: false };
    public string StatusText { get; private set; } = "未启用";

    public MesReporter(SqliteStorage storage, Func<int, ChannelCollector?> findCollector, Action<string> log)
    {
        _storage = storage;
        _findCollector = findCollector;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    }

    public void Start(string baseUrl)
    {
        if (IsRunning)
            return;

        BaseUrl = baseUrl.Trim().TrimEnd('/');
        StatusText = "启动中";
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        _log($"[MES] 已启动上报与补传任务 -> {BaseUrl}");
    }

    public async Task StopAsync()
    {
        if (_cts is null)
            return;

        _cts.Cancel();
        try
        {
            if (_loopTask is not null)
                await _loopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _loopTask = null;
            StatusText = "已停止";
            _log("[MES] 已停止上报任务");
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var batch = _storage.GetPendingOutbox(limit: 10);
                if (batch.Count == 0)
                {
                    StatusText = "在线(无积压)";
                    await DelaySafeAsync(1000, ct).ConfigureAwait(false);
                    continue;
                }

                foreach (var item in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    bool ok = await UploadOneAsync(item, ct).ConfigureAwait(false);
                    if (!ok)
                    {
                        StatusText = "离线/重试中";
                        await DelaySafeAsync(2000, ct).ConfigureAwait(false);
                        break; // 当前网络不通，立即退避等待下轮补传，避免逐条超时刷屏
                    }
                    StatusText = "在线";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                StatusText = "异常重试中";
                _log($"[MES] 循环异常：{ex.Message}");
                await DelaySafeAsync(2000, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> UploadOneAsync(OutboxItem item, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(item.PayloadJson, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{BaseUrl}/api/telemetry", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _storage.MarkOutboxRetry(item.Id, $"HTTP {(int)resp.StatusCode}");
                return false;
            }

            _storage.MarkOutboxSent(item.Id);

            // 检查 MES 响应里是否顺带下发了 pendingCmd（控制指令）
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            await TryHandlePendingCmdAsync(body, item.ChannelId, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _storage.MarkOutboxRetry(item.Id, ex.Message);
            return false;
        }
    }

    private async Task TryHandlePendingCmdAsync(string jsonBody, int fallbackChannelId, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        if (!doc.RootElement.TryGetProperty("pendingCmd", out var cmd) || cmd.ValueKind != JsonValueKind.Object)
            return;

        if (!cmd.TryGetProperty("cmdId", out var cmdIdEl) || !cmdIdEl.TryGetInt64(out long cmdId))
            return;

        // 幂等去重：同一个 cmdId 只执行一次
        lock (_processedCmdIds)
        {
            if (!_processedCmdIds.Add(cmdId))
            {
                _log($"[MES] 忽略重复下发的 cmdId={cmdId}");
                return;
            }
        }

        int mode = cmd.TryGetProperty("mode", out var mEl) ? mEl.GetInt32() : 0;
        int channelId = cmd.TryGetProperty("channelId", out var cEl) ? cEl.GetInt32() : fallbackChannelId;
        var collector = _findCollector(channelId) ?? _findCollector(1);

        bool ok = false;
        string error = "";
        if (collector is null)
        {
            error = $"找不到通道 {channelId}";
        }
        else if (collector.Config.ChannelId <= 0)
        {
            error = "通道配置无效";
        }
        else
        {
            try
            {
                await collector.SetModeAsync((ushort)Math.Clamp(mode, 0, 2), ct).ConfigureAwait(false);
                ok = true;
                _log($"[MES] 执行远端指令 cmdId={cmdId} channel={collector.Config.Name} mode={mode} 成功");
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _log($"[MES] 执行远端指令 cmdId={cmdId} 失败：{ex.Message}");
            }
        }

        await SendAckAsync(cmdId, channelId, mode, ok, error, ct).ConfigureAwait(false);
    }

    private async Task SendAckAsync(long cmdId, int channelId, int mode, bool ok, string error, CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                cmdId,
                channelId,
                deviceId = $"CH-{channelId:D2}",
                mode,
                ok,
                error,
                executedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{BaseUrl}/api/command/ack", content, ct).ConfigureAwait(false);
            _log($"[MES] ACK 回执已上报 cmdId={cmdId} ok={ok} HTTP={(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            _log($"[MES] ACK 回执上报失败 cmdId={cmdId}：{ex.Message}");
        }
    }

    private static async Task DelaySafeAsync(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _http.Dispose();
    }
}
