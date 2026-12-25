using System.Collections.Concurrent;
using System.Threading.Channels;
using BatteryMonitor.Models;
using BatteryMonitor.Services;
using Serilog;

namespace BatteryMonitor;

public partial class MainForm : Form
{
    private readonly Channel<TelemetrySample> _sampleChannel = Channel.CreateBounded<TelemetrySample>(
        new BoundedChannelOptions(200)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly ConcurrentQueue<string> _logQueue = new();
    private readonly List<ChannelCollector> _collectors = new();
    private readonly Dictionary<int, DataGridViewRow> _rowByChannel = new();
    private readonly AlarmEngine _alarmEngine = new();
    private readonly SqliteStorage _storage = new();
    private readonly MesReporter _mesReporter; // 阶段 4 新增：MES 断网补传 + cmdId/ACK 闭环
    private LocalMultiPlcSimulator? _sim;

    public MainForm()
    {
        InitializeComponent();
        _mesReporter = new MesReporter(
            _storage,
            channelId => _collectors.FirstOrDefault(c => c.Config.ChannelId == channelId),
            AppendLog
        );
        InitChannels();
    }

    private void InitChannels()
    {
        var configs = new[]
        {
            new ChannelConfig { ChannelId = 1, Name = "CH-01 手机Termux", Host = "127.0.0.1", Port = 5020 },
            new ChannelConfig { ChannelId = 2, Name = "CH-02 本地模拟A",  Host = "127.0.0.1", Port = 5021 },
            new ChannelConfig { ChannelId = 3, Name = "CH-03 本地模拟B",  Host = "127.0.0.1", Port = 5022 },
            new ChannelConfig { ChannelId = 4, Name = "CH-04 本地模拟C",  Host = "127.0.0.1", Port = 5023 },
        };

        foreach (var cfg in configs)
        {
            var collector = new ChannelCollector(cfg, _sampleChannel.Writer, AppendLog);
            _collectors.Add(collector);

            int idx = dgvChannels.Rows.Add(
                cfg.Name,
                $"{cfg.Host}:{cfg.Port}",
                DeviceState.Disconnected.ToString(),
                "--", "--", "--", "--", "0", "0", "0", "--", ""
            );
            var row = dgvChannels.Rows[idx];
            row.Tag = cfg.ChannelId;
            _rowByChannel[cfg.ChannelId] = row;
        }

        if (dgvChannels.Rows.Count > 0)
            dgvChannels.Rows[0].Selected = true;

        uiTimer.Start();
        UpdateStatusBar();
        AppendLog($"系统就绪（阶段 4）：SQLite WAL 已初始化 -> {_storage.DbPath}（MES 上报默认关闭，点击按钮开启）");
    }

    private void AppendLog(string msg)
    {
        _logQueue.Enqueue($"[{DateTime.Now:HH:mm:ss.fff}] {msg}");
        Log.Information("{Message}", msg);
    }

    private void uiTimer_Tick(object? sender, EventArgs e)
    {
        bool dirtyStats = false;

        while (_sampleChannel.Reader.TryRead(out var s))
        {
            if (!_rowByChannel.TryGetValue(s.ChannelId, out var row))
                continue;

            // 1. 阶段 3：有效采样写入 SQLite 历史表 + Outbox 发件箱 + 曲线图
            if (s.State == DeviceState.Connected)
            {
                _storage.RecordSample(s);
                chartPanel.AddPoint(s.ChannelId, s.TemperatureC);
                dirtyStats = true;
            }

            // 2. 阶段 2：告警引擎评估 + 告警表落盘
            var alarmEvents = _alarmEngine.Evaluate(s);
            foreach (var ev in alarmEvents)
            {
                _storage.RecordAlarm(ev);
                dirtyStats = true;

                string tag = ev.IsActive ? $"[告警触发/{ev.Level}]" : "[告警恢复]";
                string line = $"{tag} [{ev.ChannelName}] {ev.Message}";
                _logQueue.Enqueue($"[{ev.Timestamp:HH:mm:ss.fff}] {line}");

                if (ev.IsActive && ev.Level == AlarmLevel.Critical)
                    Log.Error("{Channel} {Code} {Message}", ev.ChannelName, ev.Code, ev.Message);
                else if (ev.IsActive)
                    Log.Warning("{Channel} {Code} {Message}", ev.ChannelName, ev.Code, ev.Message);
                else
                    Log.Information("{Channel} {Code} {Message}", ev.ChannelName, ev.Code, ev.Message);
            }

            // 3. 更新表格
            int activeAlarms = _alarmEngine.GetActiveCount(s.ChannelId);
            row.Cells[2].Value = s.State.ToString();
            row.Cells[3].Value = s.State == DeviceState.Connected ? $"{s.TemperatureC:F1} ℃" : "--";
            row.Cells[4].Value = s.State == DeviceState.Connected ? $"{s.VoltageV:F2} V" : "--";
            row.Cells[5].Value = s.State == DeviceState.Connected ? $"{s.RawBatteryC:F1} ℃" : "--";
            row.Cells[6].Value = s.State == DeviceState.Connected ? FormatMode(s.Mode) : "--";
            row.Cells[7].Value = s.OkCount.ToString();
            row.Cells[8].Value = s.FailCount.ToString();
            row.Cells[9].Value = activeAlarms.ToString();
            row.Cells[10].Value = s.Timestamp.ToString("HH:mm:ss");
            row.Cells[11].Value = s.LastError;

            row.DefaultCellStyle.BackColor = s.State switch
            {
                DeviceState.Fault => Color.FromArgb(255, 220, 220),
                DeviceState.Connecting => Color.FromArgb(255, 248, 225),
                DeviceState.Connected when activeAlarms > 0 => Color.FromArgb(255, 240, 195),
                DeviceState.Connected => Color.FromArgb(232, 248, 236),
                _ => Color.White
            };
        }

        if (dirtyStats)
            UpdateStatusBar();

        int drained = 0;
        while (drained < 30 && _logQueue.TryDequeue(out var logLine))
        {
            txtLog.AppendText(logLine + Environment.NewLine);
            drained++;
        }
    }

    private void UpdateStatusBar()
    {
        var (hist, alarms, pending) = _storage.GetStats();
        lblStorageStatus.Text = $"历史入库: {hist} 条  |  告警记录: {alarms} 条  |  待补传 MES(Outbox): {pending} 条  |  MES: {_mesReporter.StatusText}";
    }

    private static string FormatMode(ushort mode) => mode switch
    {
        0 => "0-正常",
        1 => "1-加热",
        2 => "2-故障",
        _ => mode.ToString()
    };

    private void btnStartSim_Click(object? sender, EventArgs e)
    {
        if (_sim is not null)
        {
            _sim.Dispose();
            _sim = null;
            btnStartSim.Text = "启动模拟 PLC (5021-5023)";
            AppendLog("已停止内置模拟 PLC (5021-5023)");
            return;
        }

        _sim = new LocalMultiPlcSimulator(
            (5021, 26.5, 4.18),
            (5022, 29.0, 4.05),
            (5023, 31.2, 3.92)
        );
        _sim.StartAll();
        btnStartSim.Text = "停止模拟 PLC (5021-5023)";
        AppendLog("已启动内置模拟 PLC：127.0.0.1:5021 / 5022 / 5023");
    }

    private void btnStartAll_Click(object? sender, EventArgs e)
    {
        foreach (var c in _collectors)
            c.Start();
        AppendLog("已启动全部 4 个通道采集器");
    }

    private async void btnStopAll_Click(object? sender, EventArgs e)
    {
        btnStopAll.Enabled = false;
        try
        {
            await Task.WhenAll(_collectors.Select(c => c.StopAsync()));
            AppendLog("已停止全部 4 个通道采集器");
        }
        finally
        {
            btnStopAll.Enabled = true;
        }
    }

    private void btnOpenLogs_Click(object? sender, EventArgs e)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start("explorer.exe", dir);
    }

    private void btnOpenData_Click(object? sender, EventArgs e)
    {
        string dir = Path.GetDirectoryName(_storage.DbPath)!;
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start("explorer.exe", dir);
    }

    private async void btnToggleMes_Click(object? sender, EventArgs e)
    {
        if (_mesReporter.IsRunning)
        {
            btnToggleMes.Enabled = false;
            try
            {
                await _mesReporter.StopAsync();
                btnToggleMes.Text = "开启 MES 上报";
                txtMesUrl.Enabled = true;
            }
            finally
            {
                btnToggleMes.Enabled = true;
                UpdateStatusBar();
            }
            return;
        }

        string url = txtMesUrl.Text.Trim();
        if (string.IsNullOrEmpty(url))
        {
            AppendLog("[MES] 请输入有效的 MES 地址，例如 http://127.0.0.1:8080");
            return;
        }
        _mesReporter.Start(url);
        btnToggleMes.Text = "停止 MES 上报";
        txtMesUrl.Enabled = false;
        UpdateStatusBar();
    }

    private async Task SendModeToSelectedAsync(ushort mode)
    {
        if (dgvChannels.SelectedRows.Count == 0)
        {
            AppendLog("请先在表格中选中一个通道");
            return;
        }
        int channelId = (int)dgvChannels.SelectedRows[0].Tag!;
        var collector = _collectors.FirstOrDefault(c => c.Config.ChannelId == channelId);
        if (collector is null) return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await collector.SetModeAsync(mode, cts.Token);
        }
        catch (Exception ex)
        {
            AppendLog($"[{collector.Config.Name}] 写入失败：{ex.Message}");
        }
    }

    private async void btnModeNormal_Click(object? sender, EventArgs e) => await SendModeToSelectedAsync(0);
    private async void btnModeHeat_Click(object? sender, EventArgs e) => await SendModeToSelectedAsync(1);
    private async void btnModeFault_Click(object? sender, EventArgs e) => await SendModeToSelectedAsync(2);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        uiTimer.Stop();
        _mesReporter.Dispose();
        foreach (var c in _collectors)
            c.Dispose();
        _sim?.Dispose();
        _storage.Dispose();
        base.OnFormClosing(e);
    }
}
