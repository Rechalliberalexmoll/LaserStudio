namespace LaserStudio.Core.Protocol;

/// <summary>字节流传输抽象：真实串口、虚拟设备回环都实现它。</summary>
public interface ITransport : IDisposable
{
    bool IsOpen { get; }
    void Open();
    void Close();
    /// <summary>尽力写完全部字节。</summary>
    void Write(ReadOnlySpan<byte> data);
    /// <summary>当前可读字节数，无数据返回 0。</summary>
    int BytesAvailable { get; }
    /// <summary>读取若干字节，返回实际读到的数量（无数据返回 0，不阻塞）。</summary>
    int Read(Span<byte> buffer);
}
