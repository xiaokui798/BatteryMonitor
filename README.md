# BatteryMonitor

基于 C# / .NET 8.0 WinForms 的多通道电池温度/电压监控 Demo，用于练习 Modbus TCP 协议实现、异步采集解耦、告警规则、SQLite 持久化及 MES 断网补传闭环。

## 功能概览

- **Modbus TCP 客户端**（`Protocol/ModbusTcpClient.cs`）：手写 MBAP 头、`0x03` 读保持寄存器、`0x06` 写单个寄存器及回显校验，`SemaphoreSlim(1,1)` 串行化单连接收发。
- **多通道采集与重连**（`Services/ChannelCollector.cs`）：4 通道独立后台 `Task`，四态状态机（`Disconnected / Connecting / Connected / Fault`），指数退避重连（`500ms → 5s`）。
- **UI 解耦**（`MainForm.cs`）：采集线程写入有界 `Channel<TelemetrySample>`（容量 `200`，`DropOldest`），UI 定时器每 `200ms` 批量刷新表格与曲线。
- **日志与告警**（`Program.cs`、`Services/AlarmEngine.cs`）：`Serilog` 按天滚动文件日志；告警规则包含 3 帧防抖与滞回缓冲带（`45℃/42℃`、`60℃/57℃`、欠压/过压）。
- **持久化与曲线**（`Services/SqliteStorage.cs`、`Controls/TempChartPanel.cs`）：SQLite WAL 模式建 `telemetry_history`、`alarm_events`、`mes_outbox` 三张表；原生 GDI+ 双缓冲绘制最近 120 帧温度曲线。
- **MES 补传与控制闭环**（`Services/MesReporter.cs`）：按 HTTP 2xx 确认出队，断网保留重传；支持 `pendingCmd` 按 `cmdId` 去重执行 `0x06` 并回传 `/api/command/ack`。

## 环境与依赖

- Windows 10/11，Visual Studio 2022/2026（`.NET 桌面开发` 工作负载），`.NET 8.0 SDK`
- NuGet：`Serilog 4.4.2`、`Serilog.Sinks.File 8.0.0`、`Microsoft.Data.Sqlite 8.0.14`

## 快速运行

1. 用 Visual Studio 打开 `BatteryMonitor.slnx` 并按 `F5`。
2. 点击 **`启动模拟 PLC (5021-5023)`** → 点击 **`启动采集`**。
3. 选中在线通道，可点击 **`设为加热(1)`** / **`设为故障(2)`** / **`设为正常(0)`** 测试 `0x06` 写入与告警触发/恢复。
4. 可选接入手机 Termux 作为 `CH-01`：手机运行 `python ~/plc_slave.py`（`5020`），电脑运行 `adb forward tcp:5020 tcp:5020`。
5. 可选开启 MES 上报：填写地址（默认 `http://127.0.0.1:8080`）后点击 **`开启 MES 上报`**。

## 寄存器映射（40001–40004）

| 偏移 | 含义 | 换算 |
| --- | --- | --- |
| `0` | 当前温度 | `/ 10.0` (℃) |
| `1` | 当前电压 | `/ 100.0` (V) |
| `2` | 控制模式（可写 `0x06`） | `0`=正常，`1`=加热，`2`=故障 |
| `3` | 基准/原始电池温度 | `/ 10.0` (℃) |
