using LaserStudio.Core.Job;
using LaserStudio.Core.Protocol;
using LaserStudio.Core.Sim;
using Xunit;

namespace LaserStudio.Core.Tests;

public class SessionSimulationTests
{
    private static (VirtualLaserDevice dev, LaserSession session) Create()
    {
        var dev = new VirtualLaserDevice { AutoStatusIntervalMs = 5, AdvanceStep = 20 };
        var session = new LaserSession(dev.HostTransport);
        return (dev, session);
    }

    private static JobSpec BuildSpec(int rasterW, int rasterH, int pointCount)
    {
        var mask = new RasterMask(rasterW, rasterH);
        var rnd = new Random(1234);
        for (int y = 0; y < rasterH; y++)
            for (int x = 0; x < rasterW; x++)
                mask[x, y] = rnd.Next(3) == 0;
        var pts = new PixelPoint[pointCount];
        for (int i = 0; i < pointCount; i++) pts[i] = new PixelPoint(100 + i * 3, 200 + (i * 17) % 97);
        return new JobSpec
        {
            Raster = new RasterJob { Mask = mask, CenterX = 800, CenterY = 750, Power = 90, Speed = 15 },
            Vector = new VectorJob { Points = pts, CenterX = 820, CenterY = 760, Width = 300, Height = 200, Power = 85, Speed = 25 },
            RepeatCount = 2,
        };
    }

    [Fact]
    public async Task Connect_Handshake_ReadsDeviceInfo()
    {
        var (dev, session) = Create();
        try
        {
            var st = await session.ConnectAsync(2000);
            Assert.NotNull(st);
            Assert.Equal(80, st!.WorkWidthMm);
            Assert.Equal(75, st.WorkHeightMm);
            Assert.Equal(0.05, st.PixelSizeMm, 6);
            Assert.Equal(0x0102, st.SoftwareVersion);
            Assert.True(dev.StatusFramesEmitted >= 1);
        }
        finally { session.Dispose(); dev.Dispose(); }
    }

    [Fact]
    public async Task SendJob_DeliversExactBuffer_AndStartsEngraving()
    {
        var (dev, session) = Create();
        try
        {
            await session.ConnectAsync(2000);
            var spec = BuildSpec(200, 150, 300); // 栅格 150*25=3750B + 1200B = 4950B → 2 包
            var prepared = JobPacketizer.Prepare(spec);
            Assert.Equal(2, prepared.TotalPackets);

            await session.StartJobAsync(spec);
            Assert.Equal(prepared.Buffer, dev.ReceivedData);
            Assert.Equal(1, dev.StartCount);
            Assert.Equal(0, dev.ChecksumErrors);
            Assert.Equal(prepared.Header, dev.LastHeader);

            var phases = new List<JobPhase>();
            var prog = new SyncProgress(p => phases.Add(p.Phase));
            var final = await session.WaitForCompletionAsync(prog, 5000);
            Assert.NotNull(final);
            Assert.Contains(JobPhase.Engraving, phases);
            Assert.Equal(JobPhase.Completed, phases[^1]);
            Assert.False(final!.IsEngraving);
            Assert.Equal(100, final.ProgressRaw);
        }
        finally { session.Dispose(); dev.Dispose(); }
    }

    [Fact]
    public async Task SendJob_DroppedPackets_AreRetransmitted()
    {
        var (dev, session) = Create();
        try
        {
            await session.ConnectAsync(2000);
            // 40KB 数据 → 11 包，丢前 3 个数据包
            var spec = BuildSpec(640, 400, 1250); // 栅格 400*80=32000 + 5000 = 37000 → 10 包
            var prepared = JobPacketizer.Prepare(spec);
            Assert.True(prepared.TotalPackets >= 9);
            dev.DropNextDataPackets = 3;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await session.StartJobAsync(spec);
            sw.Stop();
            Assert.Equal(prepared.Buffer, dev.ReceivedData);
            Assert.Equal(1, dev.StartCount);
            Assert.True(sw.ElapsedMilliseconds < 5000, $"重发过程耗时过长：{sw.ElapsedMilliseconds}ms");
            Assert.True(dev.DataBytesReceived == prepared.Buffer.Length);
        }
        finally { session.Dispose(); dev.Dispose(); }
    }

    [Fact]
    public async Task Pause_Resume_Stop_ReflectedInStatus()
    {
        var (dev, session) = Create();
        try
        {
            await session.ConnectAsync(2000);
            session.Pause();
            var st = await session.WaitStatusAsync(s => s.IsPaused, 500);
            Assert.NotNull(st);

            session.Resume();
            st = await session.WaitStatusAsync(s => !s.IsPaused, 500);
            Assert.NotNull(st);

            session.SetRotary(true); // 0x02 十字定位灯开（沿用 API 旧名）
            Assert.NotNull(await session.WaitStatusAsync(s => s.IsCrossLightOn, 500));
            session.SetRotary(false);
            Assert.NotNull(await session.WaitStatusAsync(s => !s.IsCrossLightOn, 500));

            session.CenterLocation(100, 120, 30, 40);
            Assert.NotNull(await session.WaitStatusAsync(s => s.IsPreviewing, 500));
            Assert.Equal((100, 120, 30, 40), dev.CenterLocation);
            session.StopPreview();

            session.MoveTo(123, 456);
            await session.WaitStatusAsync(_ => dev.LastMoveTo != null, 500);
            Assert.Equal((123, 456), dev.LastMoveTo);
            Assert.Equal((123, 456), (dev.RawX, dev.RawY));

            session.BackToOrigin();
            await session.WaitStatusAsync(_ => dev.BackOriginCount == 1, 500);

            session.SetSmartPositioning(true);
            await session.WaitStatusAsync(_ => dev.SmartMode, 500);
            session.SetSmartPositioning(false);
            await session.WaitStatusAsync(_ => !dev.SmartMode, 500);

            session.SetLaser1064(true);
            Assert.NotNull(await session.WaitStatusAsync(s => s.IsLaser1064On, 500));
            session.SetLaser1064(false);

            session.Stop();
            st = await session.WaitStatusAsync(s => !s.IsEngraving && !s.IsPaused, 500);
            Assert.NotNull(st);
        }
        finally { session.Dispose(); dev.Dispose(); }
    }

    [Fact]
    public async Task Preview_Setting_Simulate_RoundTrip()
    {
        var (dev, session) = Create();
        try
        {
            await session.ConnectAsync(2000);
            session.PreviewBox(320, 240, 100, 50);
            var st = await session.WaitStatusAsync(s => s.IsPreviewing, 500);
            Assert.NotNull(st);
            Assert.Equal((320, 240, 100, 50), dev.PreviewBox);

            session.StopPreview();
            st = await session.WaitStatusAsync(s => !s.IsPreviewing, 500);
            Assert.NotNull(st);

            session.SetPowerSpeed(77, 33);   // 界面速度 33% -> 协议深度字节 = 100-33 = 67
            st = await session.WaitStatusAsync(s => s.PowerRaw == 77, 500);
            Assert.NotNull(st);
            Assert.Equal(67, st!.StandbyRaw);

            session.SetWeakPrecision(120, 2);
            st = await session.WaitStatusAsync(s => s.PrecisionLevel == 2, 500);
            Assert.NotNull(st);
            Assert.Equal(120, st!.DepthRaw);

            var pts = new[] { new PixelPoint(10, 20), new PixelPoint(300, 400), new PixelPoint(65535, 1) };
            session.Simulate(pts);
            await session.WaitStatusAsync(_ => dev.SimulatedPoints.Count == 3, 500);
            Assert.Equal(pts, dev.SimulatedPoints);
        }
        finally { session.Dispose(); dev.Dispose(); }
    }

    [Fact]
    public async Task LargeJob_IsSentCompletely()
    {
        var (dev, session) = Create();
        try
        {
            await session.ConnectAsync(2000);
            var spec = BuildSpec(1600, 1200, 5000); // 栅格 1200*200=240000B + 20000B ≈ 65 包
            var prepared = JobPacketizer.Prepare(spec);
            Assert.True(prepared.TotalPackets >= 60);
            await session.StartJobAsync(spec);
            Assert.Equal(prepared.Buffer, dev.ReceivedData);
            Assert.Equal(1, dev.StartCount);
            Assert.Equal(0, dev.ChecksumErrors);
        }
        finally { session.Dispose(); dev.Dispose(); }
    }

    private sealed class SyncProgress : IProgress<JobProgress>
    {
        private readonly Action<JobProgress> _onReport;
        public SyncProgress(Action<JobProgress> onReport) => _onReport = onReport;
        public void Report(JobProgress value) => _onReport(value);
    }
}
