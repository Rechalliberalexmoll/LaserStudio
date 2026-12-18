using System.IO.Ports;

namespace LaserStudio.Core.Protocol;

/// <summary>真实串口：921600 8N1（jSerialComm 原实现只设了波特率，其余用默认值）。</summary>
public sealed class SerialTransport : ITransport
{
    private readonly SerialPort _port;
    private readonly byte[] _scratch = new byte[8192];
    private readonly object _writeLock = new object();
    public string PortName { get; }

    public SerialTransport(string portName, int baudRate = 921600)
    {
        PortName = portName;
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            ReadTimeout = 200,
            WriteTimeout = 1000,
            ReadBufferSize = 8192,
            WriteBufferSize = 8192,
        };
    }

    public bool IsOpen => _port.IsOpen;
    public void Open() { if (!_port.IsOpen) _port.Open(); }
    public void Close() { try { if (_port.IsOpen) _port.Close(); } catch { /* 忽略关闭异常 */ } }
    public void Dispose() { Close(); _port.Dispose(); }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (!_port.IsOpen) throw new InvalidOperationException($"串口 {PortName} 未打开");
        // WriteTimeout 丢数据风险大，直接整包写（Windows 驱动带缓冲，原实现同样整包 write）
        lock (_writeLock) { _port.Write(data.ToArray(), 0, data.Length); }
    }

    public int BytesAvailable
    {
        get
        {
            try { return _port.IsOpen ? _port.BytesToRead : 0; }
            catch { return 0; }
        }
    }

    public int Read(Span<byte> buffer)
    {
        try
        {
            if (!_port.IsOpen) return 0;
            int avail = _port.BytesToRead;
            if (avail <= 0) return 0;
            int want = Math.Min(avail, Math.Min(buffer.Length, _scratch.Length));
            int n = _port.Read(_scratch, 0, want);
            if (n > 0) _scratch.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
        catch { return 0; }
    }

    /// <summary>枚举可用串口（原实现会跳过名称含 Bluetooth 的口，这里只列出并标注，由上层决定）。</summary>
    public static string[] ListPorts() => SerialPort.GetPortNames().OrderBy(p => p).ToArray();
}
