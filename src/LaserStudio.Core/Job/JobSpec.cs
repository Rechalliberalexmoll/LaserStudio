using LaserStudio.Core.Protocol;

namespace LaserStudio.Core.Job;

/// <summary>设备像素坐标系下的一个点（0~65535），传输为 4 字节大端 xH xL yH yL。</summary>
public readonly record struct PixelPoint(int X, int Y);

public sealed class RasterJob
{
    /// <summary>位图数据（已 1bpp 打包，行优先 MSB-first）。</summary>
    public required RasterMask Mask { get; init; }
    /// <summary>区域中心 X（设备像素）。</summary>
    public int CenterX { get; init; }
    public int CenterY { get; init; }
    public int Power { get; init; } = 100;
    /// <summary>速度值（0~100，越大越慢；= 100 - 界面滑块）。</summary>
    public int Speed { get; init; } = 10;
}

public sealed class VectorJob
{
    /// <summary>按出光顺序排列的点；设备端按顺序连线/打点。</summary>
    public required IReadOnlyList<PixelPoint> Points { get; init; }
    public int CenterX { get; init; }
    public int CenterY { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Power { get; init; } = 100;
    public int Speed { get; init; } = 10;
}

/// <summary>一次雕刻任务的完整描述：栅格/矢量可单独存在或混合。</summary>
public sealed class JobSpec
{
    public RasterJob? Raster { get; init; }
    public VectorJob? Vector { get; init; }
    /// <summary>重复次数 1..N。</summary>
    public int RepeatCount { get; init; } = 1;
    /// <summary>是否启用 1064 激光（写入次数字节 bit7）。</summary>
    public bool Laser1064 { get; init; }

    public bool IsEmpty => Raster == null && Vector == null;
}

public sealed record PreparedJob(JobHeader Header, byte[] Buffer, byte[] HeaderFrame)
{
    public int TotalPackets => Buffer.Length == 0 ? 0 : (Buffer.Length + Proto.MaxDataPacketPayload - 1) / Proto.MaxDataPacketPayload;
}

public static class JobPacketizer
{
    /// <summary>原公式：扇区数 = (34 + 栅格字节数 + 矢量字节数) / 4094 + 1。</summary>
    public static int FlashSectorCount(int dataBytes) => (Proto.JobBufferPrefix + dataBytes) / 4094 + 1;

    public static int VectorBytes(int pointCount) => pointCount * 4;

    /// <summary>把任务描述打成 0x64 任务头 + 顺序数据缓冲（= 栅格字节 + 矢量点流）。</summary>
    public static PreparedJob Prepare(JobSpec spec)
    {
        if (spec.IsEmpty) throw new InvalidOperationException("任务为空");
        if (spec.RepeatCount is < 1 or > 127) throw new ArgumentOutOfRangeException(nameof(spec.RepeatCount), "重复次数需 1..127");

        byte[] rasterBytes = Array.Empty<byte>();
        int rasterW = 0, rasterH = 0, rasterCx = 0, rasterCy = 0, rasterPower = 0, rasterSpeed = 0;
        if (spec.Raster is { } r)
        {
            rasterBytes = r.Mask.Pack();
            rasterW = r.Mask.Width;
            rasterH = r.Mask.Height;
            rasterCx = r.CenterX;
            rasterCy = r.CenterY;
            rasterPower = Clamp(r.Power, 0, 100);
            rasterSpeed = Clamp(r.Speed, 0, 100);
        }

        var points = spec.Vector?.Points ?? Array.Empty<PixelPoint>();
        if (spec.Vector != null && points.Count == 0)
        {
            // 只有空矢量对象时忽略矢量区
        }
        int vectorOffset = Proto.JobBufferPrefix + rasterBytes.Length;
        int pointCount = points.Count;

        var buffer = new byte[rasterBytes.Length + VectorBytes(pointCount)];
        Buffer.BlockCopy(rasterBytes, 0, buffer, 0, rasterBytes.Length);
        int pos = rasterBytes.Length;
        for (int i = 0; i < pointCount; i++)
        {
            var p = points[i];
            buffer[pos++] = (byte)((p.X >> 8) & 0xFF);
            buffer[pos++] = (byte)(p.X & 0xFF);
            buffer[pos++] = (byte)((p.Y >> 8) & 0xFF);
            buffer[pos++] = (byte)(p.Y & 0xFF);
        }

        int repeat = spec.RepeatCount & 0x7F;
        if (spec.Laser1064) repeat |= Proto.RepeatFlag1064;

        var v = spec.Vector;

        // 原软件（Android PackCutUtil type=2 / PC diao_ke）任务头约定：
        // 功率/速度/中心在栅格区与矢量区**永远填实际值**，空区只把宽高置 0。
        // 矢量-only 时若把栅格功率/速度填 0，真机会回原点后不出光、不动。
        if (spec.Raster == null && v != null)
        {
            rasterCx = v.CenterX;
            rasterCy = v.CenterY;
            rasterPower = Clamp(v.Power, 0, 100);
            rasterSpeed = Clamp(v.Speed, 0, 100);
        }
        int vectorCx = v?.CenterX ?? rasterCx;
        int vectorCy = v?.CenterY ?? rasterCy;
        int vectorPower = v != null ? Clamp(v.Power, 0, 100) : rasterPower;
        int vectorSpeed = v != null ? Clamp(v.Speed, 0, 100) : rasterSpeed;

        var header = new JobHeader
        {
            FlashSectorCount = FlashSectorCount(buffer.Length),
            Version = 1,
            RasterCenterX = rasterCx,
            RasterCenterY = rasterCy,
            RasterWidth = rasterW,
            RasterHeight = rasterH,
            RasterOffset = Proto.JobBufferPrefix,
            RasterPower = rasterPower,
            RasterSpeed = rasterSpeed,
            VectorCenterX = vectorCx,
            VectorCenterY = vectorCy,
            VectorWidth = v?.Width ?? 0,
            VectorHeight = v?.Height ?? 0,
            VectorOffset = vectorOffset,
            VectorPower = vectorPower,
            VectorSpeed = vectorSpeed,
            VectorPointCount = pointCount,
            RepeatFlags = repeat,
        };
        return new PreparedJob(header, buffer, CommandFrame.BuildJobHeader(header));
    }

    /// <summary>数据包负载切片：第 seq 包从 seq*4000 起，最多 4000 字节。</summary>
    public static ReadOnlySpan<byte> Slice(byte[] buffer, int seq)
    {
        int offset = seq * Proto.MaxDataPacketPayload;
        if (offset >= buffer.Length) return ReadOnlySpan<byte>.Empty;
        return buffer.AsSpan(offset, Math.Min(Proto.MaxDataPacketPayload, buffer.Length - offset));
    }

    /// <summary>模拟雕刻点流：按原实现，每点 4 字节 (xH,xL,yH,yL)。</summary>
    public static byte[] EncodePoints(IReadOnlyList<PixelPoint> points)
    {
        var payload = new byte[points.Count * 4];
        int pos = 0;
        for (int i = 0; i < points.Count; i++)
        {
            payload[pos++] = (byte)((points[i].X >> 8) & 0xFF);
            payload[pos++] = (byte)(points[i].X & 0xFF);
            payload[pos++] = (byte)((points[i].Y >> 8) & 0xFF);
            payload[pos++] = (byte)(points[i].Y & 0xFF);
        }
        return payload;
    }

    /// <summary>预览框：4×16BE = 中心X、中心Y、宽、高。</summary>
    public static byte[] EncodePreviewBox(int centerX, int centerY, int width, int height)
    {
        var p = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(0, 2), (ushort)centerX);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2, 2), (ushort)centerY);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(4, 2), (ushort)width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(6, 2), (ushort)height);
        return p;
    }

    private static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
}
