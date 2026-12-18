using LaserStudio.Core.Job;
using LaserStudio.Core.Protocol;
using Xunit;

namespace LaserStudio.Core.Tests;

public class ProtocolFrameTests
{
    [Fact]
    public void QueryFrame_MatchesOriginalBytes()
    {
        // 原实现：new byte[]{-85, 1, 0, 6, 0, 0} + jiao_yan → 末尾 00 B2
        var frame = CommandFrame.Build(Proto.CmdQuery);
        Assert.Equal(new byte[] { 0xAB, 0x01, 0x00, 0x06, 0x00, 0xB2 }, frame);
        Assert.True(Checksums.VerifyPrefixSum16(frame));
    }

    [Fact]
    public void PauseFrame_MatchesOriginalBytes()
    {
        // 原实现：{-85, 8, 0, 6, 0, 0}
        var frame = CommandFrame.Build(Proto.CmdPause);
        Assert.Equal(0xAB, frame[0]);
        Assert.Equal(0x08, frame[1]);
        Assert.Equal(6, (frame[2] << 8) | frame[3]);
        Assert.Equal(new byte[] { 0x00, 0xB9 }, frame[4..6]); // 0xAB+8+0+6 = 0xB9
    }

    [Fact]
    public void PreviewBoxFrame_ExactBytes()
    {
        // ming_ling_yu_lan(100, 200, 30, 40) → AB 04 00 0E 00 64 00 C8 00 1E 00 28 02 2F
        var payload = JobPacketizer.EncodePreviewBox(100, 200, 30, 40);
        var frame = CommandFrame.Build(Proto.CmdPreviewOn, payload);
        Assert.Equal(new byte[] { 0xAB, 0x04, 0x00, 0x0E, 0x00, 0x64, 0x00, 0xC8, 0x00, 0x1E, 0x00, 0x28, 0x02, 0x2F }, frame);
    }

    [Fact]
    public void PowerSpeedFrame_MatchesOriginalLayout()
    {
        // 原实现：{40, 0, 11, rg, jd, 0, 0, 0, 0, 0, 0} 是旧 0x28 协议；0xAB 协议为 85,11,0,8,gl,sd,0,0
        var frame = CommandFrame.Build(Proto.CmdSetPowerSpeed, new byte[] { 80, 20 });
        Assert.Equal(new byte[] { 0xAB, 0x0B, 0x00, 0x08, 80, 20 }, frame[..6]);
        Assert.True(Checksums.VerifyPrefixSum16(frame));
        Assert.Equal(8, (frame[2] << 8) | frame[3]);
    }

    [Fact]
    public void DataPacket_LayoutAndChecksum()
    {
        var data = new byte[] { 1, 2, 3, 4, 5 };
        var frame = CommandFrame.BuildDataPacket(7, data);
        Assert.Equal(5 + 8, frame.Length);
        Assert.Equal(0xAB, frame[0]);
        Assert.Equal(0x65, frame[1]);
        Assert.Equal(frame.Length, (frame[2] << 8) | frame[3]);
        Assert.Equal(7, (frame[4] << 8) | frame[5]);
        Assert.Equal(data, frame[6..11]);
        Assert.True(Checksums.VerifyPrefixSum16(frame));
    }

    [Fact]
    public void DataPacket_RejectsOversizePayload()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CommandFrame.BuildDataPacket(0, new byte[4001]));
        var ok = CommandFrame.BuildDataPacket(0, new byte[4000]);
        Assert.Equal(4008, (ok[2] << 8) | ok[3]);
    }

    [Fact]
    public void StatusFrame_RoundTrip()
    {
        var raw = StatusFrame.Build(2, 0x0103, 80, 75, 400, 600, 44, 12, 90, 5, 17, 0x12, 0x02 | (2 << 3) | 0x40, 0x33, 200);
        var st = StatusFrame.Parse(raw);
        Assert.Equal(2, st.HardwareVersion);
        Assert.Equal(0x0103, st.SoftwareVersion);
        Assert.Equal(80, st.WorkWidthMm);
        Assert.Equal(75, st.WorkHeightMm);
        Assert.Equal(0.05, st.PixelSizeMm, 6);
        Assert.Equal(20.0, st.XMm, 6);
        Assert.Equal(30.0, st.YMm, 6);
        Assert.Equal(44, st.ProgressRaw);
        Assert.Equal(17, st.PacketSeq);
        Assert.True(st.IsEngraving);
        Assert.True(st.IsPaused);
        Assert.False(st.IsPreviewing);
        Assert.Equal(Proto.StateWaitingData, st.State);
        Assert.Equal(2, st.PrecisionLevel);
        Assert.True(st.IsLaser1064On);
        Assert.True(st.SupportsWeakLight && st.SupportsPrecision && !st.SupportsSimulate && st.SupportsRotary && st.SupportsLaser1064);
        Assert.True(st.ChecksumValid);
    }

    [Fact]
    public void StatusFrame_RejectsBadChecksum()
    {
        var raw = StatusFrame.Build(1, 1, 80, 75, 0, 0, 0, 0, 100, 0, 0, 0, 0, 0);
        raw[10] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => StatusFrame.Parse(raw));
    }

    [Fact]
    public void StatusFrame_TryParse_ResyncsAfterGarbageAndBadFrame()
    {
        var good = StatusFrame.Build(1, 0x0102, 80, 75, 10, 20, 0, 0, 100, 0, 5, 0, 0, 0x37);
        var bad = (byte[])good.Clone();
        bad[12] ^= 0x01; // 破坏校验但保留 0xBA 帧头
        var buffer = new byte[2 + 28 + 3 + 28];
        buffer[0] = 0x12; buffer[1] = 0x34;
        bad.CopyTo(buffer, 2);
        buffer[30] = 0x55; buffer[31] = 0x66; buffer[32] = 0x77;
        good.CopyTo(buffer, 33);

        int consumed = StatusFrame.TryParse(buffer, out var frame);
        Assert.Null(frame);                // 第一个伪帧校验失败
        Assert.Equal(3, consumed);         // 跳过 2 字节垃圾 + 1 字节伪帧头
        consumed = StatusFrame.TryParse(buffer.AsSpan(consumed), out frame);
        Assert.NotNull(frame);
        Assert.Equal(5, frame!.PacketSeq);
        Assert.Equal(58, consumed); // 段内偏移 30 找到帧头 + 28 字节
    }
}
