using System.Buffers.Binary; // 提供大端序/小端序读写工具类
using System.Net.Sockets;    // 提供 TcpClient / NetworkStream

namespace BatteryMonitor.Protocol;

/// <summary>
/// 手写工业级 Modbus TCP 客户端（不依赖 NModbus，直接掌控 MBAP 分帧、大端序与异常码）
/// 对标 Java 里的自定义协议 Socket 客户端，这里用 .NET 原生 TcpClient + async/await 实现。
/// </summary>
public sealed class ModbusTcpClient : IDisposable // IDisposable = 对标 Java 的 AutoCloseable
{
    private readonly string _host;
    private readonly int _port;
    private readonly byte _unitId;
    private readonly int _timeoutMs;

    private TcpClient? _tcp;             // ? 表示可为 null（开启了 Nullable 检查）
    private NetworkStream? _stream;
    private ushort _txId;                // 事务标识符（每发一帧递增，用于校验响应是否对应本次请求）
    private readonly SemaphoreSlim _ioLock = new(1, 1); // 异步互斥锁（对标 Java 的 Semaphore(1)）：保证同一条 TCP 连接同一时刻只跑一个请求-响应

    public bool IsConnected => _tcp is { Connected: true } && _stream is not null;

    public ModbusTcpClient(string host, int port, byte unitId = 1, int timeoutMs = 2000)
    {
        _host = host;
        _port = port;
        _unitId = unitId;
        _timeoutMs = timeoutMs;
    }

    public async Task ConnectAsync(CancellationToken ct) // Task ≈ Java CompletableFuture；CancellationToken 用于协作式取消
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false); // ConfigureAwait(false) = 续延不必切回 UI 线程，减少死锁和切换开销
        try
        {
            CloseInternal();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct); // using = 对标 Java try-with-resources
            timeoutCts.CancelAfter(_timeoutMs); // 连接超时控制

            var tcp = new TcpClient { NoDelay = true }; // NoDelay=true 关闭 Nagle 算法，降低工控小包延迟
            await tcp.ConnectAsync(_host, _port, timeoutCts.Token).ConfigureAwait(false);
            _tcp = tcp;
            _stream = tcp.GetStream();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// 0x03 读保持寄存器（Read Holding Registers）
    /// </summary>
    public async Task<ushort[]> ReadHoldingRegistersAsync(ushort startAddress, ushort quantity, CancellationToken ct)
    {
        if (quantity is 0 or > 125)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Modbus 0x03 单次读取数量必须在 1~125 之间");

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            ushort txId = unchecked(++_txId); // unchecked = 溢出 65535 后自动回绕到 0，不抛异常

            // 构造 12 字节请求帧：MBAP(7字节) + PDU(5字节)
            // [0..1] txId | [2..3] protocolId(0) | [4..5] length(6=unitId+5) | [6] unitId | [7] 0x03 | [8..9] start | [10..11] qty
            byte[] req = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), txId); // Modbus 规定大端序（高字节在前）
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), 0);    // 协议 ID 固定为 0
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(4, 2), 6);    // 后续字节数 = 1(unitId) + 5(PDU)
            req[6] = _unitId;
            req[7] = 0x03;
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(8, 2), startAddress);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(10, 2), quantity);

            var (respTxId, pdu) = await SendAndReceiveAsync(req, txId, ct).ConfigureAwait(false);
            if (respTxId != txId)
                throw new IOException($"事务 ID 不匹配：期望 {txId}，收到 {respTxId}");

            byte func = pdu[0];
            if ((func & 0x80) != 0) // 最高位为 1 表示从站返回 Modbus 异常响应（如 0x83）
                throw new IOException($"Modbus 异常响应：func=0x{func:X2}, code=0x{pdu[1]:X2}");

            if (func != 0x03)
                throw new IOException($"返回功能码异常：期望 0x03，收到 0x{func:X2}");

            int byteCount = pdu[1];
            int expectedBytes = quantity * 2;
            if (byteCount != expectedBytes || pdu.Length != 2 + expectedBytes)
                throw new IOException($"返回数据长度异常：期望 {expectedBytes} 字节，收到 {byteCount} 字节");

            ushort[] result = new ushort[quantity];
            for (int i = 0; i < quantity; i++)
            {
                result[i] = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(2 + i * 2, 2)); // 每 2 字节还原一个寄存器值
            }
            return result;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// 0x06 写单个保持寄存器（带严格回显校验，修复旧版 WinFormsApp1 丢弃回显的缺陷）
    /// </summary>
    public async Task WriteSingleRegisterAsync(ushort registerAddress, ushort value, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            ushort txId = unchecked(++_txId);

            byte[] req = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), txId);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(4, 2), 6);
            req[6] = _unitId;
            req[7] = 0x06;
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(8, 2), registerAddress);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(10, 2), value);

            var (respTxId, pdu) = await SendAndReceiveAsync(req, txId, ct).ConfigureAwait(false);
            if (respTxId != txId)
                throw new IOException($"写响应事务 ID 不匹配：期望 {txId}，收到 {respTxId}");

            byte func = pdu[0];
            if ((func & 0x80) != 0)
                throw new IOException($"Modbus 写异常：func=0x{func:X2}, code=0x{pdu[1]:X2}");

            if (func != 0x06 || pdu.Length != 5)
                throw new IOException($"写响应格式异常：func=0x{func:X2}, len={pdu.Length}");

            // Modbus 协议规定 0x06 成功时原样回显地址与值
            ushort echoAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1, 2));
            ushort echoVal = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3, 2));
            if (echoAddr != registerAddress || echoVal != value)
                throw new IOException($"写回显不一致：期望 [{registerAddress}]={value}，实际 [{echoAddr}]={echoVal}");
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<(ushort txId, byte[] pdu)> SendAndReceiveAsync(byte[] req, ushort expectedTxId, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeoutMs);
        var token = timeoutCts.Token;

        await _stream!.WriteAsync(req, token).ConfigureAwait(false);
        await _stream.FlushAsync(token).ConfigureAwait(false);

        // 1. 先精确读满 7 字节 MBAP 帧头（解决 TCP 拆包/粘包的关键）
        byte[] mbap = new byte[7];
        await ReadExactAsync(_stream, mbap, token).ConfigureAwait(false);

        ushort respTxId = BinaryPrimitives.ReadUInt16BigEndian(mbap.AsSpan(0, 2));
        ushort protoId = BinaryPrimitives.ReadUInt16BigEndian(mbap.AsSpan(2, 2));
        ushort length = BinaryPrimitives.ReadUInt16BigEndian(mbap.AsSpan(4, 2));
        if (protoId != 0)
            throw new IOException($"非法协议 ID：{protoId}");

        int pduLen = length - 1; // length 包含 1 字节 unitId
        if (pduLen is < 1 or > 253)
            throw new IOException($"非法 PDU 长度：{pduLen}");

        // 2. 再按帧头声明的长度精确读满 PDU
        byte[] pdu = new byte[pduLen];
        await ReadExactAsync(_stream, pdu, token).ConfigureAwait(false);
        return (respTxId, pdu);
    }

    /// <summary>
    /// 严格读满 buffer.Length 字节；TCP 是字节流而非消息边界，单次 ReadAsync 可能只返回一半数据
    /// </summary>
    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
                throw new IOException("远端设备已关闭 TCP 连接");
            offset += n;
        }
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
            throw new IOException("尚未连接或连接已断开");
    }

    public void Disconnect()
    {
        CloseInternal();
    }

    private void CloseInternal()
    {
        try { _stream?.Dispose(); } catch { /* 释放连接时忽略次生错误 */ }
        try { _tcp?.Dispose(); } catch { }
        _stream = null;
        _tcp = null;
    }

    public void Dispose()
    {
        CloseInternal();
        _ioLock.Dispose();
    }
}