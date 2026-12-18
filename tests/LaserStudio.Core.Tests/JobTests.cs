using LaserStudio.Core.Job;
using LaserStudio.Core.Protocol;
using Xunit;

namespace LaserStudio.Core.Tests;

public class JobTests
{
    [Fact]
    public void RasterMask_PackUsesMsbFirstRowMajor_BlackIsOne()
    {
        var m = new RasterMask(10, 2); // 每行 2 字节
        m[0, 0] = true; m[2, 0] = true; m[9, 0] = true;
        m[7, 1] = true; m[8, 1] = true;
        Assert.Equal(new byte[] { 0xA0, 0x40, 0x01, 0x80 }, m.Pack());

        var back = RasterMask.Unpack(m.Pack(), 10, 2);
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 10; x++)
                Assert.Equal(m[x, y], back[x, y]);
    }

    [Fact]
    public void RasterMask_WidthMultipleOf8HasNoPaddingByte()
    {
        var m = new RasterMask(16, 1);
        Assert.Equal(2, m.BytesPerRow);
        Assert.Equal(2, m.ByteLength);
    }

    [Fact]
    public void FlashSectorFormula_MatchesOriginal()
    {
        // 原式：shan_qu = (34 + len_tu + len_shi_liang) / 4094 + 1
        Assert.Equal(1, JobPacketizer.FlashSectorCount(0));
        Assert.Equal(1, JobPacketizer.FlashSectorCount(4059));  // 34+4059 = 4093 → 0+1
        Assert.Equal(2, JobPacketizer.FlashSectorCount(4060));  // 34+4060 = 4094 → 1+1
        Assert.Equal(11, JobPacketizer.FlashSectorCount(4094 * 10));
    }

    [Fact]
    public void JobHeader_ExactBytesAndBufferLayout()
    {
        var mask = new RasterMask(16, 2);
        for (int x = 0; x < 16; x++) mask[x, 0] = true; // 第一行全 1 → FF FF
        mask[0, 1] = true;                              // 第二行 → 80 00
        var points = new[] { new PixelPoint(0x1234, 0x5678), new PixelPoint(1, 2) };
        var spec = new JobSpec
        {
            Raster = new RasterJob { Mask = mask, CenterX = 100, CenterY = 200, Power = 80, Speed = 20 },
            Vector = new VectorJob { Points = points, CenterX = 110, CenterY = 210, Width = 20, Height = 30, Power = 70, Speed = 30 },
            RepeatCount = 3,
        };
        var job = JobPacketizer.Prepare(spec);

        // 数据缓冲 = 栅格 4 字节 + 点 8 字节
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0x80, 0x00, 0x12, 0x34, 0x56, 0x78, 0x00, 0x01, 0x00, 0x02 }, job.Buffer);
        Assert.Equal(34 + 4, job.Header.VectorOffset);
        Assert.Equal(34, job.Header.RasterOffset);
        Assert.Equal(2, job.Header.VectorPointCount);
        Assert.Equal(3, job.Header.RepeatFlags);
        Assert.Equal(1, job.Header.FlashSectorCount);

        // 逐字节核对 0x64 帧
        var expectedPayload = new byte[]
        {
            0x00, 0x01,              // 扇区数
            0x01,                    // 版本
            0x00, 0x64, 0x00, 0xC8,  // 栅格中心 100,200
            0x00, 0x10, 0x00, 0x02,  // 栅格 16x2
            0x00, 0x22,              // 栅格偏移 34
            80, 20,                  // 栅格功率/速度
            0x00, 0x6E, 0x00, 0xD2,  // 矢量中心 110,210
            0x00, 0x14, 0x00, 0x1E,  // 矢量 20x30
            0x00, 0x00, 0x00, 0x26,  // 矢量偏移 38
            70, 30,                  // 矢量功率/速度
            0x00, 0x00, 0x00, 0x02,  // 点数 2
            3,                       // 次数
        };
        Assert.Equal(40, job.HeaderFrame.Length);
        Assert.Equal(0xAB, job.HeaderFrame[0]);
        Assert.Equal(0x64, job.HeaderFrame[1]);
        Assert.Equal(40, (job.HeaderFrame[2] << 8) | job.HeaderFrame[3]);
        Assert.Equal(expectedPayload, job.HeaderFrame[4..38]);
        Assert.True(Checksums.VerifyPrefixSum16(job.HeaderFrame));
    }

    [Fact]
    public void RepeatFlags_Encodes1064Bit()
    {
        var spec = new JobSpec
        {
            Vector = new VectorJob { Points = new[] { new PixelPoint(1, 1) } },
            RepeatCount = 2, Laser1064 = true,
        };
        var job = JobPacketizer.Prepare(spec);
        Assert.Equal(0x82, job.Header.RepeatFlags);
    }

    [Fact]
    public void PureVectorJob_HeaderLayoutAndPenSentinelPoints()
    {
        // 描边切割：纯矢量任务，点流含断笔哨兵 (30000,30000) 落笔 / (50000,50000) 抬笔
        var points = new[] { new PixelPoint(30000, 30000), new PixelPoint(10, 20), new PixelPoint(50000, 50000) };
        var spec = new JobSpec
        {
            Vector = new VectorJob { Points = points, CenterX = 320, CenterY = 300, Width = 640, Height = 600, Power = 55, Speed = 45 },
            RepeatCount = 1,
        };
        var job = JobPacketizer.Prepare(spec);

        Assert.Equal(34, job.Header.RasterOffset);
        Assert.Equal(34, job.Header.VectorOffset);          // 无栅格数据，矢量区紧跟逻辑缓冲起点
        Assert.Equal(3, job.Header.VectorPointCount);
        Assert.Equal(0, job.Header.RasterWidth);
        Assert.Equal(0, job.Header.RasterHeight);
        // 原软件约定：矢量-only 时栅格区中心/功率/速度与矢量区一致填实际值（填 0 真机会回原点不动）
        Assert.Equal(320, job.Header.RasterCenterX);
        Assert.Equal(300, job.Header.RasterCenterY);
        Assert.Equal(55, job.Header.RasterPower);
        Assert.Equal(45, job.Header.RasterSpeed);
        Assert.Equal(320, job.Header.VectorCenterX);
        Assert.Equal(600, job.Header.VectorHeight);
        Assert.Equal(55, job.Header.VectorPower);
        Assert.Equal(45, job.Header.VectorSpeed);
        Assert.Equal(12, job.Buffer.Length);                // 3 点 × 4 字节
        // 哨兵点字节：30000=0x7530、50000=0xC350（大端 xH xL yH yL）
        Assert.Equal(new byte[] { 0x75, 0x30, 0x75, 0x30, 0x00, 0x0A, 0x00, 0x14, 0xC3, 0x50, 0xC3, 0x50 }, job.Buffer);
        Assert.Equal(1, job.TotalPackets);
    }

    [Fact]
    public void PacketSlicing_SplitsInto4000ByteChunks()
    {
        var data = new byte[9000];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 7);
        Assert.Equal(3, (data.Length + 3999) / 4000);
        Assert.Equal(4000, JobPacketizer.Slice(data, 0).Length);
        Assert.Equal(4000, JobPacketizer.Slice(data, 1).Length);
        Assert.Equal(1000, JobPacketizer.Slice(data, 2).Length);
        Assert.True(JobPacketizer.Slice(data, 3).IsEmpty);
        Assert.Equal(data[8000], JobPacketizer.Slice(data, 2)[0]);
    }
}
