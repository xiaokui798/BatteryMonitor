using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace BatteryMonitor.Services;

/// <summary>
/// 内置多通道模拟 PLC（监听 127.0.0.1:5021/5022/5023），方便不插手机时也能做 3 通道压测；
/// 通道 1 默认指向 127.0.0.1:5020（手机 Termux plc_slave.py），形成“真假混合 4 通道”。
/// </summary>
public sealed class LocalMultiPlcSimulator : IDisposable
{
    private readonly List<SingleSimPlc> _plcs = new();

    public LocalMultiPlcSimulator(params (int port, double baseTempC, double baseVoltV)[] specs) // params ≈ Java 可变参数 ...
    {
        foreach (var (port, baseTempC, baseVoltV) in specs)
        {
            _plcs.Add(new SingleSimPlc(port, baseTempC, baseVoltV));
        }
    }

    public void StartAll()
    {
        foreach (var p in _plcs)
            p.Start();
    }

    public void StopAll()
    {
        foreach (var p in _plcs)
            p.Stop();
    }

    public void Dispose()
    {
        StopAll();
        foreach (var p in _plcs)
            p.Dispose();
    }

    private sealed class SingleSimPlc : IDisposable
    {
        private readonly int _port;
        private readonly double _baseTempC;
        private readonly double _baseVoltV;
        private readonly ushort[] _regs = new ushort[10];
        private readonly object _lock = new(); // 保护多寄存器读写一致性（对标 Java 的 synchronized 锁对象）
        private double _offsetC;
        private readonly Random _rng = new();

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;

        public SingleSimPlc(int port, double baseTempC, double baseVoltV)
        {
            _port = port;
            _baseTempC = baseTempC;
            _baseVoltV = baseVoltV;
            _regs[0] = (ushort)Math.Round(baseTempC * 10);
            _regs[1] = (ushort)Math.Round(baseVoltV * 100);
            _regs[2] = 0;
            _regs[3] = (ushort)Math.Round(baseTempC * 10);
        }

        public void Start()
        {
            if (_listener is not null)
                return;

            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _port); // 仅监听 127.0.0.1
            _listener.Start();
            _ = Task.Run(() => SensorLoopAsync(_cts.Token)); // _ = 表示故意忽略返回的 Task 引用，消除编译警告
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _cts?.Dispose();
            _cts = null;
        }

        private async Task SensorLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                lock (_lock) // lock = 对标 Java 的 synchronized (_lock)
                {
                    ushort mode = _regs[2];
                    double targetOffset = mode switch
                    {
                        1 => 25.0, // 加热模式：相对基准再升 25℃
                        2 => 42.0, // 故障模式：相对基准再升 42℃
                        _ => 0.0
                    };
                    // 一阶热惯性曲线：每次推进 15% 差值
                    _offsetC += (targetOffset - _offsetC) * 0.15;
                    double jitter = (_rng.NextDouble() - 0.5) * 0.4;
                    double temp = Math.Clamp(_baseTempC + _offsetC + jitter, 0, 120);
                    double volt = Math.Clamp(_baseVoltV + (_rng.NextDouble() - 0.5) * 0.04, 2.5, 4.5);

                    _regs[0] = (ushort)Math.Round(temp * 10);
                    _regs[1] = (ushort)Math.Round(volt * 100);
                    _regs[3] = (ushort)Math.Round(_baseTempC * 10);
                }
                try { await Task.Delay(500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener is not null)
            {
                try
                {
                    var tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch { break; }
            }
        }

        private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
        {
            using var _ = tcp;
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            byte[] mbap = new byte[7];

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!await ReadExactOrEofAsync(stream, mbap, ct).ConfigureAwait(false))
                        break;

                    ushort txId = BinaryPrimitives.ReadUInt16BigEndian(mbap.AsSpan(0, 2));
                    ushort protoId = BinaryPrimitives.ReadUInt16BigEndian(mbap.AsSpan(2, 2));
                    ushort length = BinaryPrimitives.ReadUInt16BigEndian(mbap.AsSpan(4, 2));
                    byte unitId = mbap[6];
                    int pduLen = length - 1;
                    if (protoId != 0 || pduLen < 1 || pduLen > 253)
                        break;

                    byte[] pdu = new byte[pduLen];
                    if (!await ReadExactOrEofAsync(stream, pdu, ct).ConfigureAwait(false))
                        break;

                    byte func = pdu[0];
                    if (func == 0x03 && pdu.Length == 5)
                    {
                        ushort start = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1, 2));
                        ushort qty = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3, 2));
                        if (qty == 0 || start + qty > _regs.Length)
                        {
                            await SendExceptionAsync(stream, txId, unitId, func, 0x02, ct).ConfigureAwait(false);
                            continue;
                        }
                        byte[] resp = new byte[7 + 2 + qty * 2];
                        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), txId);
                        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 0);
                        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), (ushort)(3 + qty * 2));
                        resp[6] = unitId;
                        resp[7] = 0x03;
                        resp[8] = (byte)(qty * 2);
                        lock (_lock)
                        {
                            for (int i = 0; i < qty; i++)
                                BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(9 + i * 2, 2), _regs[start + i]);
                        }
                        await stream.WriteAsync(resp, ct).ConfigureAwait(false);
                    }
                    else if (func == 0x06 && pdu.Length == 5)
                    {
                        ushort addr = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1, 2));
                        ushort val = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3, 2));
                        if (addr >= _regs.Length)
                        {
                            await SendExceptionAsync(stream, txId, unitId, func, 0x02, ct).ConfigureAwait(false);
                            continue;
                        }
                        lock (_lock)
                        {
                            _regs[addr] = val;
                        }
                        byte[] resp = new byte[12];
                        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), txId);
                        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 0);
                        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 6);
                        resp[6] = unitId;
                        pdu.CopyTo(resp.AsSpan(7));
                        await stream.WriteAsync(resp, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendExceptionAsync(stream, txId, unitId, func, 0x01, ct).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // 客户端断开或取消
            }
        }

        private static async Task<bool> ReadExactOrEofAsync(NetworkStream stream, byte[] buf, CancellationToken ct)
        {
            int off = 0;
            while (off < buf.Length)
            {
                int n = await stream.ReadAsync(buf.AsMemory(off, buf.Length - off), ct).ConfigureAwait(false);
                if (n == 0) return false;
                off += n;
            }
            return true;
        }

        private static async Task SendExceptionAsync(NetworkStream stream, ushort txId, byte unitId, byte func, byte exc, CancellationToken ct)
        {
            byte[] resp = new byte[9];
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), txId);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 3);
            resp[6] = unitId;
            resp[7] = (byte)(func | 0x80);
            resp[8] = exc;
            await stream.WriteAsync(resp, ct).ConfigureAwait(false);
        }

        public void Dispose() => Stop();
    }
}