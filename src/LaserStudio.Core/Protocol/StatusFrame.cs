using System.Buffers.Binary;

namespace LaserStudio.Core.Protocol;

/// <summary>设备 → 主机 28 字节状态帧（0xBA 开头，末 2 字节校验）。</summary>
public sealed class StatusFrame
{
    public const int Length = Proto.StatusFrameLength;
    private readonly byte[] _raw;

    private StatusFrame(byte[] raw) => _raw = raw;

    public ReadOnlySpan<byte> Raw => _raw;

    /// <summary>响应命令字（APK WriteOrNotify 用 [1]==1 识别状态帧；PC 端未解析）。</summary>
    public byte ReplyCommand => _raw[1];
    /// <summary>帧内声明长度（PC 端未解析，待实测确认是否等于 28）。</summary>
    public int DeclaredLength => (_raw[2] << 8) | _raw[3];

    public byte HardwareVersion => _raw[4];
    public int SoftwareVersion => BinaryPrimitives.ReadUInt16BigEndian(_raw.AsSpan(5, 2));
    public int WorkWidthMm => BinaryPrimitives.ReadUInt16BigEndian(_raw.AsSpan(7, 2));
    public int WorkHeightMm => BinaryPrimitives.ReadUInt16BigEndian(_raw.AsSpan(9, 2));
    public int RawX => BinaryPrimitives.ReadUInt16BigEndian(_raw.AsSpan(11, 2));
    public int RawY => BinaryPrimitives.ReadUInt16BigEndian(_raw.AsSpan(13, 2));

    /// <summary>分辨率计数，像素尺寸(mm) = 10.0 / 该值；默认 200 → 0.05mm/px。</summary>
    public int ResolutionDivisor => _raw[24];
    public double PixelSizeMm => ResolutionDivisor == 0 ? 0.05 : 10.0 / ResolutionDivisor;
    public double XMm => RawX * PixelSizeMm;
    public double YMm => RawY * PixelSizeMm;

    /// <summary>原代码命名为 jin_du 的字节：雕刻中作为进度（0~100），其它场景含义待实测。</summary>
    public byte ProgressRaw => _raw[15];
    public byte DepthRaw => _raw[16];
    public byte PowerRaw => _raw[17];
    public byte StandbyRaw => _raw[18];

    /// <summary>包序号：发送阶段为设备期望收到的下一包/已确认到的位置；雕刻阶段可能作为进度相关值。</summary>
    public int PacketSeq => BinaryPrimitives.ReadUInt16BigEndian(_raw.AsSpan(19, 2));

    public byte Flags1 => _raw[21];
    public byte Flags2 => _raw[22];
    public byte MachineType => _raw[23];
    /// <summary>设备类型（APK DeviceInfoUtil.deviceType，原 PC 端未解析）。</summary>
    public byte DeviceType => _raw[25];

    public bool IsEngraving => (Flags1 & Proto.Flag1Engraving) != 0;
    public bool IsPaused => (Flags1 & Proto.Flag1Paused) != 0;
    public bool IsPreviewing => (Flags1 & Proto.Flag1Previewing) != 0;
    /// <summary>十字定位灯（PC 端旧版代码误命名为“滚轴”）。</summary>
    public bool IsCrossLightOn => (Flags1 & Proto.Flag1CrossLight) != 0;
    public bool IsRotaryOn => IsCrossLightOn; // 兼容旧命名
    public bool IsOfflineEngraving => (Flags1 & Proto.Flag1OfflineEngraving) != 0;
    public bool IsRealtimeEngraving => (Flags1 & Proto.Flag1RealtimeEngraving) != 0;
    public bool IsSimulatingEngraving => (Flags1 & Proto.Flag1Simulating) != 0;
    public bool IsIap => (Flags1 & Proto.Flag1Iap) != 0;
    public bool IsBootloader => Flags1 == 0x01;
    /// <summary>状态2 bit7：正在/已完成 IAP 擦除（APK 字段 iapClear）。</summary>
    public bool IsIapClear => (Flags2 & Proto.Flag2IapClearing) != 0;

    /// <summary>状态2低 3 位：0 空闲 / 1 忙 / 2 等待数据包 / 3 已收包处理中。</summary>
    public int State => Flags2 & 0x07;
    public int PrecisionLevel => (Flags2 >> 3) & 0x03;
    public bool IsLaser1064On => (Flags2 & Proto.Flag2Laser1064) != 0;

    public bool SupportsWeakLight => (MachineType & Proto.MachineWeakLight) != 0;
    public bool SupportsPrecision => (MachineType & Proto.MachinePrecision) != 0;
    public bool SupportsSimulate => (MachineType & Proto.MachineSimulate) != 0;
    public bool SupportsIntelligent => (MachineType & Proto.MachineIntelligent) != 0;
    public bool SupportsRotary => (MachineType & Proto.MachineRotary) != 0;
    public bool SupportsLaser1064 => (MachineType & Proto.MachineLaser1064) != 0;

    public bool ChecksumValid => Checksums.VerifyPrefixSum16(_raw);

    /// <summary>尝试从缓冲解析一帧；返回消耗的字节数（0 表示数据不足或未找到帧头）。</summary>
    public static int TryParse(ReadOnlySpan<byte> buffer, out StatusFrame? frame)
    {
        frame = null;
        int start = buffer.IndexOf(Proto.FrameStartDevice);
        if (start < 0) return buffer.Length; // 无帧头，全部丢弃
        if (buffer.Length - start < Length) return start == 0 ? 0 : start;
        var raw = buffer.Slice(start, Length).ToArray();
        if (!Checksums.VerifyPrefixSum16(raw))
            return start + 1; // 校验失败，跳过这个伪帧头继续找
        frame = new StatusFrame(raw);
        return start + Length;
    }

    public static StatusFrame Parse(byte[] raw)
    {
        if (raw.Length != Length) throw new ArgumentException($"状态帧必须 {Length} 字节", nameof(raw));
        if (raw[0] != Proto.FrameStartDevice) throw new ArgumentException("状态帧头不是 0xBA", nameof(raw));
        if (!Checksums.VerifyPrefixSum16(raw)) throw new InvalidDataException("状态帧校验失败");
        return new StatusFrame((byte[])raw.Clone());
    }

    /// <summary>测试/虚拟设备用：按字段生成 28 字节状态帧。</summary>
    public static byte[] Build(
        byte hardwareVersion, int softwareVersion, int workWidthMm, int workHeightMm,
        int rawX, int rawY, byte progress, byte depth, byte power, byte standby,
        int packetSeq, byte flags1, byte flags2, byte machineType, int resolutionDivisor = 200,
        byte reserved25 = 0)
    {
        var b = new byte[Length];
        b[0] = Proto.FrameStartDevice;
        b[4] = hardwareVersion;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(5, 2), (ushort)softwareVersion);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(7, 2), (ushort)workWidthMm);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(9, 2), (ushort)workHeightMm);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(11, 2), (ushort)rawX);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(13, 2), (ushort)rawY);
        b[15] = progress;
        b[16] = depth;
        b[17] = power;
        b[18] = standby;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(19, 2), (ushort)packetSeq);
        b[21] = flags1;
        b[22] = flags2;
        b[23] = machineType;
        b[24] = (byte)resolutionDivisor;
        b[25] = reserved25;
        Checksums.WritePrefixSum16(b);
        return b;
    }

    public override string ToString() =>
        $"HW={HardwareVersion} SW={SoftwareVersion} 工作区={WorkWidthMm}x{WorkHeightMm}mm 位置=({XMm:F2},{YMm:F2})mm " +
        $"seq={PacketSeq} state={State} 雕刻={IsEngraving} 暂停={IsPaused} 预览={IsPreviewing} " +
        $"进度={ProgressRaw} 功率={PowerRaw} 精度={PrecisionLevel} 机型=0x{MachineType:X2} 1064={IsLaser1064On}";
}
