namespace BatteryMonitor.Models;

public enum DeviceState // 设备连接状态机枚举
{
    Disconnected, // 未连接 / 已停止
    Connecting,   // 正在建立 TCP 连接
    Connected,    // 已连接且通信正常
    Fault         // 通信异常，等待退避重连
}

public sealed class ChannelConfig // 单个通道的静态配置
{
    public int ChannelId { get; init; }              // 通道编号 1~4
    public string Name { get; init; } = "";          // 通道名称
    public string Host { get; init; } = "127.0.0.1"; // 设备 IP
    public int Port { get; init; } = 5020;           // Modbus TCP 端口
    public byte UnitId { get; init; } = 1;           // Modbus 从站站号
    public int PollIntervalMs { get; init; } = 500;  // 采集周期 500ms
    public int TimeoutMs { get; init; } = 2000;      // 单次读写超时 2s
}

public sealed record TelemetrySample( // 单次采样快照（对标 Java 的 record / 不可变 DTO）
    int ChannelId,
    string ChannelName,
    string Endpoint,
    DeviceState State,
    double TemperatureC,   // 当前温度（℃）
    double VoltageV,       // 当前电压（V）
    ushort Mode,           // 模式：0=正常, 1=加热, 2=故障
    double RawBatteryC,    // 原始电池温度 / 基准温度
    long OkCount,          // 累计成功帧数
    long FailCount,        // 累计失败帧数
    DateTime Timestamp,    // 采样时间戳
    string LastError       // 最近一次错误信息
);