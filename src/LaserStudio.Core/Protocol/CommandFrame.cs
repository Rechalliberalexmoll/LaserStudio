using System.Buffers.Binary;

namespace LaserStudio.Core.Protocol;

/// <summary>主机 → 设备 命令帧构造：[0xAB, cmd, lenH, lenL, payload..., sumH, sumL]。</summary>
public static class CommandFrame
{
    public static byte[] Build(byte cmd, ReadOnlySpan<byte> payload = default)
    {
        int total = 6 + payload.Length;
        if (total > 0xFFFF) throw new ArgumentOutOfRangeException(nameof(payload), "帧长度超过 16 位");
        var frame = new byte[total];
        frame[0] = Proto.FrameStartHost;
        frame[1] = cmd;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)total);
        payload.CopyTo(frame.AsSpan(4));
        Checksums.WritePrefixSum16(frame);
        return frame;
    }

    /// <summary>
    /// 0x65 数据包：[0xAB, 0x65, lenH, lenL, seqH, seqL, data..., sumH, sumL]，len = data.Length + 8。
    /// </summary>
    public static byte[] BuildDataPacket(int seq, ReadOnlySpan<byte> data)
    {
        if (data.Length > Proto.MaxDataPacketPayload)
            throw new ArgumentOutOfRangeException(nameof(data), $"单包最多 {Proto.MaxDataPacketPayload} 字节");
        if (seq is < 0 or > 0xFFFF) throw new ArgumentOutOfRangeException(nameof(seq));
        int total = data.Length + 8;
        var frame = new byte[total];
        frame[0] = Proto.FrameStartHost;
        frame[1] = Proto.CmdDataPacket;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)total);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)seq);
        data.CopyTo(frame.AsSpan(6));
        Checksums.WritePrefixSum16(frame);
        return frame;
    }

    /// <summary>0x64 清 Flash + 任务头。负载固定 34 字节，整帧 40 字节。</summary>
    public static byte[] BuildJobHeader(JobHeader h)
    {
        int total = 40;
        var frame = new byte[total];
        frame[0] = Proto.FrameStartHost;
        frame[1] = Proto.CmdClearFlashAndJob;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)total);
        var p = frame.AsSpan(4);
        BinaryPrimitives.WriteUInt16BigEndian(p[0..2], (ushort)h.FlashSectorCount);
        p[2] = (byte)h.Version;
        BinaryPrimitives.WriteUInt16BigEndian(p[3..5], (ushort)h.RasterCenterX);
        BinaryPrimitives.WriteUInt16BigEndian(p[5..7], (ushort)h.RasterCenterY);
        BinaryPrimitives.WriteUInt16BigEndian(p[7..9], (ushort)h.RasterWidth);
        BinaryPrimitives.WriteUInt16BigEndian(p[9..11], (ushort)h.RasterHeight);
        BinaryPrimitives.WriteUInt16BigEndian(p[11..13], (ushort)h.RasterOffset);
        p[13] = (byte)h.RasterPower;
        p[14] = (byte)h.RasterSpeed;
        BinaryPrimitives.WriteUInt16BigEndian(p[15..17], (ushort)h.VectorCenterX);
        BinaryPrimitives.WriteUInt16BigEndian(p[17..19], (ushort)h.VectorCenterY);
        BinaryPrimitives.WriteUInt16BigEndian(p[19..21], (ushort)h.VectorWidth);
        BinaryPrimitives.WriteUInt16BigEndian(p[21..23], (ushort)h.VectorHeight);
        BinaryPrimitives.WriteUInt32BigEndian(p[23..27], (uint)h.VectorOffset);
        p[27] = (byte)h.VectorPower;
        p[28] = (byte)h.VectorSpeed;
        BinaryPrimitives.WriteUInt32BigEndian(p[29..33], (uint)h.VectorPointCount);
        p[33] = (byte)h.RepeatFlags;
        // [38..39] 是校验字节，由 WritePrefixSum16 覆盖
        Checksums.WritePrefixSum16(frame);
        return frame;
    }
}

/// <summary>0x64 任务头字段。坐标/尺寸单位为设备像素（默认 0.05mm）。位置传的是区域中心点（沿用原实现）。</summary>
public sealed record JobHeader
{
    public int FlashSectorCount { get; init; }
    public int Version { get; init; } = 1;
    public int RasterCenterX { get; init; }
    public int RasterCenterY { get; init; }
    public int RasterWidth { get; init; }
    public int RasterHeight { get; init; }
    public int RasterOffset { get; init; } = Proto.JobBufferPrefix;
    public int RasterPower { get; init; }
    public int RasterSpeed { get; init; }
    public int VectorCenterX { get; init; }
    public int VectorCenterY { get; init; }
    public int VectorWidth { get; init; }
    public int VectorHeight { get; init; }
    public int VectorOffset { get; init; }
    public int VectorPower { get; init; }
    public int VectorSpeed { get; init; }
    public int VectorPointCount { get; init; }
    public int RepeatFlags { get; init; } = 1;
}
