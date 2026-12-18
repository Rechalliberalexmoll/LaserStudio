using System.Buffers.Binary;
using LaserStudio.Core.Job;
using LaserStudio.Core.Protocol;

namespace LaserStudio.Core.Sim;

/// <summary>
/// 虚拟激光雕刻机：在进程内完整模拟设备端协议（校验、任务头、Flash、分包确认、状态帧），
/// 用于无硬件时的单元测试与 UI 开发；行为对齐 diao.jar 逆向出的设备状态机。
/// </summary>
public sealed class VirtualLaserDevice : IDisposable
{
    private readonly object _gate = new();
    private readonly List<byte> _rx = new();
    private readonly Queue<byte> _inbox = new(); // 设备 → 主机
    private byte[] _flash = Array.Empty<byte>();

    // 设备状态
    public byte HardwareVersion { get; set; } = 1;
    public int SoftwareVersion { get; set; } = 0x0102;
    public int WorkWidthMm { get; set; } = 80;
    public int WorkHeightMm { get; set; } = 75;
    public int ResolutionDivisor { get; set; } = 200; // 0.05mm/px
    public byte MachineType { get; set; } = 0x37;      // 弱光|精度|模拟|滚轴|1064
    public byte Flags1 { get; private set; }
    public byte Flags2Lower { get; private set; } // 精度位
    public byte Progress { get; private set; }
    public byte DepthRaw { get; private set; }
    public byte PowerRaw { get; private set; } = 100;
    public byte StandbyRaw { get; private set; }
    public int ExpectedSeq { get; private set; }
    public int StateRaw { get; private set; }
    public int RawX { get; set; }
    public int RawY { get; set; }

    // 观测/测试
    public JobHeader? LastHeader { get; private set; }
    public byte[] ReceivedData { get { lock (_gate) return (byte[])_flash.Clone(); } }
    public int DataBytesReceived { get; private set; }
    public int TotalDataBytes { get; private set; } = -1;
    public int StartCount { get; private set; }
    public int StatusFramesEmitted { get; private set; }
    public int ReceivedFrameCount { get; private set; }
    public int ChecksumErrors { get; private set; }
    public List<byte> ReceivedCommands { get; } = new();
    public List<PixelPoint> SimulatedPoints { get; } = new();
    public (int cx, int cy, int w, int h)? PreviewBox { get; private set; }
    public (int cx, int cy, int w, int h)? CenterLocation { get; private set; }
    public (int x, int y)? LastMoveTo { get; private set; }
    public int BackOriginCount { get; private set; }
    public bool SmartMode { get; private set; }

    /// <summary>接下来 N 个数据包故意丢弃（测重发）。</summary>
    public int DropNextDataPackets { get; set; }
    /// <summary>每发一帧状态是否自动推进雕刻进度。</summary>
    public bool AutoAdvanceEngraving { get; set; } = true;
    public int AdvanceStep { get; set; } = 10;
    /// <summary>主机读取且收件箱为空时是否自动回一帧状态（模拟设备持续广播状态帧）。</summary>
    public bool AutoStatusOnRead { get; set; } = true;
    /// <summary>自动状态帧周期（毫秒），模拟真机几十 Hz 的广播。</summary>
    public int AutoStatusIntervalMs { get; set; } = 20;
    private long _lastAutoEmitTick;

    public ITransport HostTransport { get; }

    public VirtualLaserDevice() => HostTransport = new HostPort(this);

    public void Dispose() => ((IDisposable)HostTransport).Dispose();

    // ───────────────────────── 主机侧传输端口 ─────────────────────────

    private bool _closed;

    private sealed class HostPort : ITransport
    {
        private readonly VirtualLaserDevice _d;
        private bool _open;
        public HostPort(VirtualLaserDevice d) => _d = d;
        public bool IsOpen => _open;
        public void Open() => _open = true;
        public void Close() { _open = false; _d._closed = true; }
        public void Dispose() { _open = false; _d._closed = true; }
        public void Write(ReadOnlySpan<byte> data) { if (!_open) throw new InvalidOperationException("虚拟端口未打开"); _d.OnHostWrite(data); }
        public int BytesAvailable
        {
            get
            {
                lock (_d._gate)
                {
                    if (_d._inbox.Count == 0 && _d.AutoStatusOnRead && !_d._closed)
                    {
                        long now = Environment.TickCount64;
                        if (now - _d._lastAutoEmitTick >= _d.AutoStatusIntervalMs)
                        {
                            _d._lastAutoEmitTick = now;
                            _d.EmitStatusLocked();
                        }
                    }
                    return _d._inbox.Count;
                }
            }
        }
        public int Read(Span<byte> buffer)
        {
            lock (_d._gate)
            {
                if (_d._inbox.Count == 0 && _d.AutoStatusOnRead) _d.EmitStatusLocked();
                int n = Math.Min(buffer.Length, _d._inbox.Count);
                for (int i = 0; i < n; i++) buffer[i] = _d._inbox.Dequeue();
                return n;
            }
        }
    }

    // ───────────────────────── 主机收帧 ─────────────────────────

    private void OnHostWrite(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            for (int i = 0; i < data.Length; i++) _rx.Add(data[i]);
            ParseHostFramesLocked();
        }
    }

    private void ParseHostFramesLocked()
    {
        while (_rx.Count > 0)
        {
            // 找帧头 0xAB
            if (_rx[0] != Proto.FrameStartHost) { _rx.RemoveAt(0); continue; }
            if (_rx.Count < 4) return;
            int len = (_rx[2] << 8) | _rx[3];
            if (len < 6 || len > 8192) { _rx.RemoveAt(0); continue; }
            if (_rx.Count < len) return;
            var frame = new byte[len];
            for (int i = 0; i < len; i++) frame[i] = _rx[i];
            _rx.RemoveRange(0, len);
            if (!Checksums.VerifyPrefixSum16(frame)) { ChecksumErrors++; continue; }
            ReceivedFrameCount++;
            HandleFrameLocked(frame);
        }
    }

    private void HandleFrameLocked(byte[] frame)
    {
        byte cmd = frame[1];
        ReceivedCommands.Add(cmd);
        switch (cmd)
        {
            case Proto.CmdQuery:
                break;
            case Proto.CmdRotaryOn:
                Flags1 |= (byte)Proto.Flag1CrossLight;
                break;
            case Proto.CmdRotaryOff:
                Flags1 &= unchecked((byte)~Proto.Flag1CrossLight);
                break;
            case Proto.CmdPreviewOn:
                if (frame.Length >= 14)
                {
                    PreviewBox = (BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4, 2)),
                                  BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(6, 2)),
                                  BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(8, 2)),
                                  BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10, 2)));
                    Flags1 |= (byte)Proto.Flag1Previewing;
                }
                break;
            case Proto.CmdPreviewOff:
                Flags1 &= unchecked((byte)~Proto.Flag1Previewing);
                PreviewBox = null;
                break;
            case Proto.CmdCenterLocation:
                if (frame.Length >= 14)
                {
                    CenterLocation = (BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4, 2)),
                                      BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(6, 2)),
                                      BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(8, 2)),
                                      BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10, 2)));
                    Flags1 |= (byte)Proto.Flag1Previewing;
                }
                break;
            case Proto.CmdMove:
                if (frame.Length >= 10)
                {
                    int mx = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4, 2));
                    int my = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(6, 2));
                    LastMoveTo = (mx, my);
                    RawX = mx; RawY = my;
                }
                break;
            case Proto.CmdBackOrigin:
                RawX = 0; RawY = 0; BackOriginCount++;
                break;
            case Proto.CmdSmartOn:
                SmartMode = true;
                break;
            case Proto.CmdSmartOff:
                SmartMode = false;
                break;
            case Proto.CmdStop:
                Flags1 &= unchecked((byte)~(Proto.Flag1Engraving | Proto.Flag1Paused));
                if (StateRaw == Proto.StateIdle) StateRaw = Proto.StateIdle;
                ExpectedSeq = 0;
                break;
            case Proto.CmdPause:
                Flags1 |= (byte)Proto.Flag1Paused;
                break;
            case Proto.CmdResume:
                Flags1 &= unchecked((byte)~Proto.Flag1Paused);
                break;
            case Proto.CmdReset:
                Flags1 = 0;
                ExpectedSeq = 0;
                StateRaw = Proto.StateIdle;
                break;
            case Proto.CmdStart:
                if (TotalDataBytes >= 0 && ExpectedSeq >= ExpectedPackets())
                {
                    StartCount++;
                    Flags1 |= (byte)Proto.Flag1Engraving;
                    Flags1 &= unchecked((byte)~Proto.Flag1Paused);
                    Progress = 0;
                    StateRaw = Proto.StateIdle;
                }
                break;
            case Proto.CmdSimulatePoints:
                SimulatedPoints.Clear();
                // 负载区间 [4, frame.Length-2)，每 4 字节一点
                for (int i = 4; i + 3 < frame.Length - 2; i += 4)
                {
                    int x = (frame[i] << 8) | frame[i + 1];
                    int y = (frame[i + 2] << 8) | frame[i + 3];
                    SimulatedPoints.Add(new PixelPoint(x, y));
                }
                break;
            case Proto.CmdSetPowerSpeed:
                if (frame.Length >= 8) { PowerRaw = frame[4]; StandbyRaw = frame[5]; }
                break;
            case Proto.CmdSetWeakPrecision:
                if (frame.Length >= 8) { DepthRaw = frame[4]; Flags2Lower = (byte)((frame[5] & 0x03) << 3); }
                break;
            case Proto.CmdLaser1064On:
                Flags2Lower |= (byte)Proto.Flag2Laser1064;
                break;
            case Proto.CmdLaser1064Off:
                Flags2Lower &= unchecked((byte)~Proto.Flag2Laser1064);
                break;
            case Proto.CmdClearFlashAndJob:
                HandleJobHeaderLocked(frame);
                break;
            case Proto.CmdDataPacket:
                HandleDataPacketLocked(frame);
                break;
            case Proto.CmdClearFlash:
                _flash = Array.Empty<byte>();
                TotalDataBytes = -1;
                ExpectedSeq = 0;
                StateRaw = Proto.StateIdle;
                break;
            case Proto.CmdFactoryReset:
                Flags1 = 0;
                PowerRaw = 100;
                DepthRaw = 0;
                Flags2Lower = 0;
                StateRaw = Proto.StateIdle;
                break;
        }
        EmitStatusLocked();
    }

    private void HandleJobHeaderLocked(byte[] frame)
    {
        // 帧布局：AB 64 00 28 | 34 字节负载 | 2 字节校验
        var p = frame.AsSpan(4, Proto.JobHeaderPayloadLength);
        var h = new JobHeader
        {
            FlashSectorCount = BinaryPrimitives.ReadUInt16BigEndian(p[0..2]),
            Version = p[2],
            RasterCenterX = BinaryPrimitives.ReadUInt16BigEndian(p[3..5]),
            RasterCenterY = BinaryPrimitives.ReadUInt16BigEndian(p[5..7]),
            RasterWidth = BinaryPrimitives.ReadUInt16BigEndian(p[7..9]),
            RasterHeight = BinaryPrimitives.ReadUInt16BigEndian(p[9..11]),
            RasterOffset = BinaryPrimitives.ReadUInt16BigEndian(p[11..13]),
            RasterPower = p[13],
            RasterSpeed = p[14],
            VectorCenterX = BinaryPrimitives.ReadUInt16BigEndian(p[15..17]),
            VectorCenterY = BinaryPrimitives.ReadUInt16BigEndian(p[17..19]),
            VectorWidth = BinaryPrimitives.ReadUInt16BigEndian(p[19..21]),
            VectorHeight = BinaryPrimitives.ReadUInt16BigEndian(p[21..23]),
            VectorOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(p[23..27]),
            VectorPower = p[27],
            VectorSpeed = p[28],
            VectorPointCount = (int)BinaryPrimitives.ReadUInt32BigEndian(p[29..33]),
            RepeatFlags = p[33],
        };
        LastHeader = h;

        int rasterBytes = h.RasterHeight * ((h.RasterWidth + 7) / 8);
        int vectorBytes = h.VectorPointCount * 4;
        TotalDataBytes = rasterBytes + vectorBytes;
        _flash = new byte[TotalDataBytes];
        DataBytesReceived = 0;
        ExpectedSeq = 0;
        StateRaw = Proto.StateWaitingData;
    }

    private void HandleDataPacketLocked(byte[] frame)
    {
        if (frame.Length < 8) return;
        int seq = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4, 2));
        int dataLen = frame.Length - 8;
        if (DropNextDataPackets > 0) { DropNextDataPackets--; return; } // 模拟丢包：不回 seq
        if (TotalDataBytes < 0 || seq != ExpectedSeq) return;           // 乱序/重复包忽略

        int offset = seq * Proto.MaxDataPacketPayload;
        int copy = Math.Min(dataLen, Math.Max(0, TotalDataBytes - offset));
        if (copy > 0)
        {
            Buffer.BlockCopy(frame, 6, _flash, offset, copy);
            DataBytesReceived += copy;
        }
        ExpectedSeq++;
        StateRaw = ExpectedSeq >= ExpectedPackets() ? Proto.StateIdle : Proto.StateWaitingData;
    }

    private int ExpectedPackets() => TotalDataBytes <= 0 ? 0 : (TotalDataBytes + Proto.MaxDataPacketPayload - 1) / Proto.MaxDataPacketPayload;

    // ───────────────────────── 状态帧 ─────────────────────────

    private void EmitStatusLocked()
    {
        if ((Flags1 & Proto.Flag1Engraving) != 0 && (Flags1 & Proto.Flag1Paused) == 0 && AutoAdvanceEngraving)
        {
            int next = Progress + AdvanceStep;
            if (next >= 100)
            {
                Progress = 100;
                Flags1 &= unchecked((byte)~Proto.Flag1Engraving);
            }
            else Progress = (byte)next;
        }

        var frame = StatusFrame.Build(
            HardwareVersion, SoftwareVersion, WorkWidthMm, WorkHeightMm,
            RawX, RawY, Progress, DepthRaw, PowerRaw, StandbyRaw,
            ExpectedSeq, Flags1, (byte)(StateRaw | Flags2Lower), MachineType, ResolutionDivisor);
        for (int i = 0; i < frame.Length; i++) _inbox.Enqueue(frame[i]);
        StatusFramesEmitted++;
    }
}
