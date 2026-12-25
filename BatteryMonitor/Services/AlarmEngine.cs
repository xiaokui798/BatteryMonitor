using BatteryMonitor.Models;

namespace BatteryMonitor.Services;

public enum AlarmLevel // 告警级别
{
    Warning,  // 警告（如高温预警）
    Critical  // 严重（如超温故障）
}

public sealed record AlarmEvent( // 单条告警/恢复事件（对标 Java record DTO）
    int ChannelId,
    string ChannelName,
    string Code,        // 告警编码，如 HIGH_TEMP / CRIT_TEMP / LOW_VOLT / HIGH_VOLT
    AlarmLevel Level,
    bool IsActive,      // true=触发告警, false=告警恢复
    double Value,       // 当前触发/恢复时的数值
    string Message,     // 人类可读描述
    DateTime Timestamp
);

/// <summary>
/// 告警引擎：阈值判断 + 防抖（连续 N 帧） + 滞回（触发与恢复留缓冲带）
/// 纯业务逻辑，不碰 UI 和文件，方便后续写单元测试。
/// </summary>
public sealed class AlarmEngine
{
    private const double WarnTempC = 45.0;      // 高温预警触发阈值
    private const double WarnTempResetC = 42.0; // 高温预警恢复阈值（滞回 3℃ 防抖动）
    private const double CritTempC = 60.0;      // 严重超温触发阈值
    private const double CritTempResetC = 57.0; // 严重超温恢复阈值（滞回 3℃）
    private const double LowVoltV = 3.40;       // 欠压触发阈值
    private const double LowVoltResetV = 3.50;  // 欠压恢复阈值（滞回 0.10V）
    private const double HighVoltV = 4.35;      // 过压触发阈值
    private const double HighVoltResetV = 4.30; // 过压恢复阈值（滞回 0.05V）
    private const int DebounceFrames = 3;       // 连续 3 帧（约 1.5s）异常才触发，过滤单帧毛刺

    // 每个 (通道, 告警码) 独立维护状态
    private sealed class RuleState
    {
        public int ConsecutiveHits; // 连续命中异常帧数
        public bool IsActive;       // 当前是否处于告警中
    }

    private readonly Dictionary<(int ChannelId, string Code), RuleState> _states = new();

    /// <summary>
    /// 当前活跃告警数量（按通道）
    /// </summary>
    public int GetActiveCount(int channelId) =>
        _states.Count(kv => kv.Key.ChannelId == channelId && kv.Value.IsActive);

    /// <summary>
    /// 评估一次采样快照，返回本次新触发或新恢复的告警事件列表
    /// </summary>
    public List<AlarmEvent> Evaluate(TelemetrySample sample)
    {
        var events = new List<AlarmEvent>();
        if (sample.State != DeviceState.Connected)
            return events; // 断线状态由状态机负责，不误报温度/电压告警

        CheckRule(sample, "WARN_TEMP", AlarmLevel.Warning,
            trigger: sample.TemperatureC >= WarnTempC,
            recover: sample.TemperatureC <= WarnTempResetC,
            value: sample.TemperatureC,
            triggerMsg: $"高温预警：{sample.TemperatureC:F1}℃ ≥ {WarnTempC:F1}℃",
            recoverMsg: $"高温预警恢复：{sample.TemperatureC:F1}℃ ≤ {WarnTempResetC:F1}℃",
            events);

        CheckRule(sample, "CRIT_TEMP", AlarmLevel.Critical,
            trigger: sample.TemperatureC >= CritTempC,
            recover: sample.TemperatureC <= CritTempResetC,
            value: sample.TemperatureC,
            triggerMsg: $"严重超温：{sample.TemperatureC:F1}℃ ≥ {CritTempC:F1}℃",
            recoverMsg: $"严重超温恢复：{sample.TemperatureC:F1}℃ ≤ {CritTempResetC:F1}℃",
            events);

        CheckRule(sample, "LOW_VOLT", AlarmLevel.Warning,
            trigger: sample.VoltageV <= LowVoltV,
            recover: sample.VoltageV >= LowVoltResetV,
            value: sample.VoltageV,
            triggerMsg: $"欠压告警：{sample.VoltageV:F2}V ≤ {LowVoltV:F2}V",
            recoverMsg: $"欠压恢复：{sample.VoltageV:F2}V ≥ {LowVoltResetV:F2}V",
            events);

        CheckRule(sample, "HIGH_VOLT", AlarmLevel.Warning,
            trigger: sample.VoltageV >= HighVoltV,
            recover: sample.VoltageV <= HighVoltResetV,
            value: sample.VoltageV,
            triggerMsg: $"过压告警：{sample.VoltageV:F2}V ≥ {HighVoltV:F2}V",
            recoverMsg: $"过压恢复：{sample.VoltageV:F2}V ≤ {HighVoltResetV:F2}V",
            events);

        return events;
    }

    private void CheckRule(
        TelemetrySample s,
        string code,
        AlarmLevel level,
        bool trigger,
        bool recover,
        double value,
        string triggerMsg,
        string recoverMsg,
        List<AlarmEvent> events)
    {
        var key = (s.ChannelId, code);
        if (!_states.TryGetValue(key, out var st))
        {
            st = new RuleState();
            _states[key] = st;
        }

        if (!st.IsActive)
        {
            if (trigger)
            {
                st.ConsecutiveHits++;
                if (st.ConsecutiveHits >= DebounceFrames)
                {
                    st.IsActive = true;
                    events.Add(new AlarmEvent(s.ChannelId, s.ChannelName, code, level, true, value, triggerMsg, s.Timestamp));
                }
            }
            else
            {
                st.ConsecutiveHits = 0; // 未连续则清零，防止零星抖动累计
            }
        }
        else if (recover)
        {
            st.IsActive = false;
            st.ConsecutiveHits = 0;
            events.Add(new AlarmEvent(s.ChannelId, s.ChannelName, code, level, false, value, recoverMsg, s.Timestamp));
        }
    }
}