using System.Threading.Channels; // 高性能异步生产者-消费者队列（对标 Java 的 BlockingQueue / ArrayBlockingQueue，但支持 async）
using BatteryMonitor.Models;
using BatteryMonitor.Protocol;

namespace BatteryMonitor.Services;

/// <summary>
/// 单通道采集器：独立后台 Task + 状态机 + 指数退避自动重连 + Channel&lt;T&gt; 非阻塞输出
/// 关键解耦：采集循环只负责把采样快照写入 _output 队列，绝不直接调用 UI Invoke 或 HTTP 上报。
/// </summary>
public sealed class ChannelCollector : IDisposable
{
    public ChannelConfig Config { get; }
    private readonly ChannelWriter<TelemetrySample> _sampleWriter; // 队列的“写入端”（生产者）
    private readonly Action<string> _log;                          // 回调委托（对标 Java 的 Consumer<String>），用于输出日志
    private readonly ModbusTcpClient _client;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private long _okCount;
    private long _failCount;
    private DeviceState _state = DeviceState.Disconnected;

    public ChannelCollector(ChannelConfig config, ChannelWriter<TelemetrySample> sampleWriter, Action<string> log)
    {
        Config = config;
        _sampleWriter = sampleWriter;
        _log = log;
        _client = new ModbusTcpClient(config.Host, config.Port, config.UnitId, config.TimeoutMs);
    }

    public void Start()
    {
        if (_loopTask is { IsCompleted: false })
            return;

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token)); // 丢到线程池后台运行（对标 Java ExecutorService.submit）
    }

    public async Task StopAsync()
    {
        if (_cts is null)
            return;

        _cts.Cancel(); // 协作式取消（对标 Java 的 Thread.interrupt / Future.cancel）
        try
        {
            if (_loopTask is not null)
                await _loopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止，不算异常
        }
        finally
        {
            _client.Disconnect();
            SetState(DeviceState.Disconnected, "已手动停止");
            _cts.Dispose();
            _cts = null;
            _loopTask = null;
        }
    }

    /// <summary>
    /// 远程写入模式寄存器（addr=2）：0=正常, 1=加热, 2=故障
    /// </summary>
    public async Task SetModeAsync(ushort mode, CancellationToken ct)
    {
        if (_state != DeviceState.Connected)
            throw new InvalidOperationException($"{Config.Name} 当前未连接（状态：{_state}），无法下发指令");

        await _client.WriteSingleRegisterAsync(2, mode, ct).ConfigureAwait(false);
        _log($"[{Config.Name}] 0x06 写入成功并校验回显：mode={mode}");
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        int backoffMs = 500; // 指数退避初始重连间隔：500ms -> 1s -> 2s -> 4s -> 5s（上限）
        const int maxBackoffMs = 5000;

        while (!ct.IsCancellationRequested)
        {
            // 阶段 A：若未连接则尝试建连
            if (!_client.IsConnected)
            {
                SetState(DeviceState.Connecting, $"尝试连接 {Config.Host}:{Config.Port}");
                try
                {
                    await _client.ConnectAsync(ct).ConfigureAwait(false);
                    backoffMs = 500; // 建连成功，退避时间重置
                    SetState(DeviceState.Connected, "TCP 连接建立成功");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _failCount); // 原子递增（对标 Java 的 AtomicLong.incrementAndGet）
                    SetState(DeviceState.Fault, ex.Message);
                    EmitSample(0, 0, 0, 0, ex.Message);
                    await DelaySafeAsync(backoffMs, ct).ConfigureAwait(false);
                    backoffMs = Math.Min(backoffMs * 2, maxBackoffMs);
                    continue;
                }
            }

            // 阶段 B：已连接状态下按周期读取 4 个保持寄存器（40001~40004）
            try
            {
                ushort[] regs = await _client.ReadHoldingRegistersAsync(0, 4, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _okCount);

                double tempC = regs[0] / 10.0;   // 寄存器 0：放大 10 倍存的整数温度
                double voltV = regs[1] / 100.0;  // 寄存器 1：放大 100 倍存的整数电压
                ushort mode = regs[2];           // 寄存器 2：0=正常, 1=加热, 2=故障
                double rawBatC = regs[3] / 10.0; // 寄存器 3：手机原始电池温度 / 基准温度

                if (_state != DeviceState.Connected)
                    SetState(DeviceState.Connected, "通信恢复");

                EmitSample(tempC, voltV, mode, rawBatC, "");
                await DelaySafeAsync(Config.PollIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failCount);
                _client.Disconnect(); // 发生通信异常主动丢弃脏连接，下次循环重新握手
                SetState(DeviceState.Fault, ex.Message);
                EmitSample(0, 0, 0, 0, ex.Message);
                await DelaySafeAsync(backoffMs, ct).ConfigureAwait(false);
                backoffMs = Math.Min(backoffMs * 2, maxBackoffMs);
            }
        }
    }

    private void SetState(DeviceState newState, string reason)
    {
        if (_state == newState)
            return;

        _state = newState;
        _log($"[{Config.Name}] 状态切换 -> {newState} ({reason})");
    }

    private void EmitSample(double tempC, double voltV, ushort mode, double rawBatC, string err)
    {
        var sample = new TelemetrySample(
            ChannelId: Config.ChannelId,
            ChannelName: Config.Name,
            Endpoint: $"{Config.Host}:{Config.Port}",
            State: _state,
            TemperatureC: tempC,
            VoltageV: voltV,
            Mode: mode,
            RawBatteryC: rawBatC,
            OkCount: Interlocked.Read(ref _okCount),
            FailCount: Interlocked.Read(ref _failCount),
            Timestamp: DateTime.Now,
            LastError: err
        );

        // TryWrite：队列满时丢弃或按策略覆盖（在 MainForm 配置 DropOldest），保证绝不反压卡死采集线程
        _sampleWriter.TryWrite(sample);
    }

    private static async Task DelaySafeAsync(int ms, CancellationToken ct)
    {
        try
        {
            await Task.Delay(ms, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 退出时立即响应取消信号，不用干等完整周期
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _client.Dispose();
    }
}