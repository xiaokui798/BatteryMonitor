# BatteryMonitor — 多通道电池监控上位机（.NET 8 / WinForms）

基于 **C# / .NET 8.0 WinForms** 实现的工业级多通道电池监控上位机，覆盖 **原生 Modbus TCP 协议栈、异步采集解耦、状态机与指数退避重连、防抖滞回告警、SQLite WAL 本地落盘、断网 Outbox 补传队列及 `cmdId/ACK` 云边控制闭环**。

> 当前仓库用于春招工业上位机 / 设备控制软件方向实战项目沉淀。

---

## 系统架构

```text
[真机设备] 安卓 Termux (plc_slave.py, 5020) ──USB adb forward──┐
[模拟设备] LocalMultiPlcSimulator (5021 / 5022 / 5023) ─────────┤
                                                                ▼
                                         ChannelCollector × 4（独立后台 Task）
                                         ├─ ModbusTcpClient（手写 0x03/0x06 + SemaphoreSlim）
                                         ├─ 状态机（Disconnected / Connecting / Connected / Fault）
                                         └─ 指数退避重连（500ms → 1s → 2s → 4s → 5s）
                                                                │
                                                  Channel<TelemetrySample>（有界 200, DropOldest）
                                                                ▼
                                                 MainForm（200ms uiTimer 批量消费）
                                         ├─ AlarmEngine（3 帧防抖 + 3℃/0.1V 滞回）
                                         ├─ Serilog（logs/battery-YYYYMMDD.log 按天滚动）
                                         ├─ TempChartPanel（原生 GDI+ 双缓冲 4 通道曲线）
                                         └─ SqliteStorage（WAL 模式：history / alarm / mes_outbox）
                                                                │
                                               MesReporter（断网 Outbox 补传 + cmdId 幂等）
                                                                ▼
                                          Spring Boot MES（/api/telemetry · /api/command/ack）
```

---

## 阶段演进与核心模块

| 阶段 | 提交说明 | 核心文件 |
| --- | --- | --- |
| 阶段 1–2 | 手写 Modbus TCP 协议、多通道采集状态机、Serilog 滚动日志、防抖滞回告警引擎、150% DPI 自适应布局 | `Protocol/ModbusTcpClient.cs`、`Services/ChannelCollector.cs`、`Services/LocalMultiPlcSimulator.cs`、`Services/AlarmEngine.cs`、`Program.cs` |
| 阶段 3 | SQLite WAL 持久化（`telemetry_history` / `alarm_events` / `mes_outbox`）+ 原生 GDI+ 双缓冲 4 通道实时温度曲线 | `Services/SqliteStorage.cs`、`Controls/TempChartPanel.cs` |
| 阶段 4 | MES 断网补传（HTTP 2xx 才出队）+ 远端 `pendingCmd` 按 `cmdId` 幂等执行 `0x06` 并回传 `ACK` 回执 | `Services/MesReporter.cs` |

### 关键工程设计点
- **手写 Modbus TCP 客户端**：完整实现 MBAP 7 字节报文头（大端序）、事务号 `txId` 校验、`0x03` 读保持寄存器、`0x06` 写单个寄存器及回显校验，使用 `SemaphoreSlim(1,1)` 保证同一 TCP 连接的异步串行收发。
- **采集与 UI 彻底解耦**：采集线程只向有界 `Channel<TelemetrySample>`（容量 `200`，`DropOldest`）非阻塞写入，绝不直接调用 `Control.Invoke`；UI 线程每 `200ms` 批量消费刷新表格和曲线。
- **告警防抖与滞回**：温度预警（`≥45℃` 触发 / `≤42℃` 恢复）、严重超温（`≥60℃` 触发 / `≤57℃` 恢复）、欠压/过压阈值均配合连续 `3` 帧防抖与缓冲带，避免单帧毛刺与阈值临界抖动刷屏。
- **事务级 Outbox 断网补传**：有效采样与待上报 JSON 在同一 SQLite 事务内写入 `telemetry_history` 和 `mes_outbox`，仅当 MES 返回 HTTP 2xx 才标记 `status = 1`。

---

## 环境与依赖

- Windows 10/11
- Visual Studio 2026（或 2022+），安装 `.NET 桌面开发` 工作负载
- `.NET 8.0 SDK`（`net8.0-windows`）
- NuGet 依赖：
  - `Serilog` (`4.4.2`)
  - `Serilog.Sinks.File` (`8.0.0`)
  - `Microsoft.Data.Sqlite` (`8.0.14`)

---

## 快速运行

1. 使用 Visual Studio 打开 `BatteryMonitor.slnx`，按 **`F5`** 启动。
2. 点击 **`启动模拟 PLC (5021-5023)`** 启动内置 3 通道模拟设备。
3. 点击 **`启动采集`**，`CH-02 ~ CH-04` 进入 `Connected` 并开始绘制实时温度曲线、写入 SQLite。
4. 选中任一在线通道，点击 **`设为加热(1)`** / **`设为故障(2)`** / **`设为正常(0)`** 验证 `0x06` 写入回显与告警触发/恢复。
5. （可选）接入安卓 Termux 真机作为 `CH-01`：
   - 手机 Termux 运行 `python ~/plc_slave.py`（监听 `5020`）；
   - 电脑终端运行 `adb forward tcp:5020 tcp:5020`；
   - 上位机 `CH-01` 将在 5 秒退避周期内自动恢复为 `Connected`。
6. （可选）MES 上报：填入 MES 服务地址（默认 `http://127.0.0.1:8080`），点击 **`开启 MES 上报`**。

---

## 寄存器约定（40001–40004）

| 偏移地址 | 含义 | 缩放规则 |
| --- | --- | --- |
| `0` | 当前温度 | `原始值 / 10.0`（℃） |
| `1` | 当前电压 | `原始值 / 100.0`（V） |
| `2` | 控制模式（可写 `0x06`） | `0`=正常，`1`=加热，`2`=故障 |
| `3` | 基准/手机原始电池温度 | `原始值 / 10.0`（℃） |
