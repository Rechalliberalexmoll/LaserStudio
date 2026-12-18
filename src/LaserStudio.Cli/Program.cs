using System.Diagnostics;
using System.Globalization;
using System.Text;
using LaserStudio.Core.Job;
using LaserStudio.Core.Protocol;
using LaserStudio.Core.Sim;

namespace LaserStudio.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "ports" => CmdPorts(),
                "status" or "probe" => await CmdStatus(args.Skip(1).ToArray()),
                "send" => await CmdSend(args.Skip(1).ToArray()),
                "selftest" => await CmdSelfTest(),
                "decode" => CmdDecode(args.Skip(1).ToArray()),
                _ => Unknown(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"错误: {ex.Message}");
            return 1;
        }
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"未知命令: {cmd}");
        PrintHelp();
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("laser-cli — 激光雕刻机协议探测/自检工具");
        Console.WriteLine("  ports                         列出系统串口");
        Console.WriteLine("  status [COM口] [--ms 1500] [--baud N]  打开串口发 0x01 查询并解码状态帧；默认先 921600 后 115200（蓝牙 SPP 口上限 115200）；省略口号则自动尝试所有串口");
        Console.WriteLine("  send COM口 <hex> [--wait 1]   发送一帧(自动加 0xAB 帧头和校验)，hex 为命令字+负载，如 \"01\" 或 \"0b 50 14\"");
        Console.WriteLine("  decode <28字节hex>            离线解码一帧状态帧");
        Console.WriteLine("  selftest                      用内置虚拟设备跑一遍：连接→下发任务→重发→开始→完成");
    }

    private static int CmdPorts()
    {
        var ports = SerialTransport.ListPorts();
        if (ports.Length == 0) { Console.WriteLine("未发现串口"); return 0; }
        foreach (var p in ports)
        {
            using var t = new SerialTransport(p);
            string note = p.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ? "  (Bluetooth，原软件会跳过)" : "";
            Console.WriteLine($"{p}{note}");
        }
        return 0;
    }

    private static async Task<int> CmdStatus(string[] args)
    {
        int ms = 1500;
        int? baudArg = null;
        var rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--ms" && i + 1 < args.Length) { ms = int.Parse(args[++i]); }
            else if (args[i] == "--baud" && i + 1 < args.Length) { baudArg = int.Parse(args[++i]); }
            else rest.Add(args[i]);
        }
        string? port = rest.Count > 0 ? rest[0] : null;
        var candidates = port != null ? new[] { port } : SerialTransport.ListPorts().Where(p => !p.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length == 0) { Console.WriteLine("没有可用串口，请检查 USB 线/驱动"); return 1; }

        foreach (var name in candidates)
        {
            int[] bauds = baudArg.HasValue ? new[] { baudArg.Value } : new[] { 921600, 115200 };
            LaserSession? session = null;
            foreach (int baud in bauds)
            {
                Console.WriteLine($"== 尝试 {name} @ {baud} 8N1 ==");
                SerialTransport transport;
                try { transport = new SerialTransport(name, baud); transport.Open(); }
                catch (Exception ex) { Console.WriteLine($"  打开失败: {ex.Message}"); continue; }
                session = new LaserSession(transport);
                int frames = 0;
                bool first = true;
                session.StatusUpdated += st =>
                {
                    frames++;
                    if (first)
                    {
                        first = false;
                        Console.WriteLine("  收到状态帧，原始字节: " + Convert.ToHexString(st.Raw.ToArray()));
                        Console.WriteLine("  " + st);
                        Console.WriteLine($"  解析: 硬件v{st.HardwareVersion} 软件v{st.SoftwareVersion} 工作区{st.WorkWidthMm}x{st.WorkHeightMm}mm " +
                                          $"显示坐标({st.XMm:F2},{st.YMm:F2})mm 像素={st.PixelSizeMm:F4}mm 机型=0x{st.MachineType:X2}" +
                                          $" [弱光={st.SupportsWeakLight} 精度={st.SupportsPrecision} 模拟={st.SupportsSimulate} 智能={st.SupportsIntelligent} 滚轴={st.SupportsRotary} 1064={st.SupportsLaser1064}] " +
                                          $"应答cmd=0x{st.ReplyCommand:X2} 声明长={st.DeclaredLength} 设备类型={st.DeviceType}");
                    }
                };
                var st = await session.ConnectAsync(1200);
                if (st == null) { Console.WriteLine("  无有效状态帧"); session.Dispose(); session = null; continue; }
                Console.WriteLine($"  连接成功，观察 {ms}ms ...");
                await Task.Delay(ms);
                var latest = session.LatestStatus!;
                Console.WriteLine($"  共收到 {frames} 帧状态，最新: seq={latest.PacketSeq} state={latest.State} 进度={latest.ProgressRaw} 功率={latest.PowerRaw} 待机/速度={latest.StandbyRaw} 标志1=0x{latest.Flags1:X2} 标志2=0x{latest.Flags2:X2}");
                return 0;
            }
            continue;
        }
        Console.WriteLine("未找到可响应的设备");
        return 1;
    }

    private static async Task<int> CmdSend(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("用法: send COM口 <hex>"); return 2; }
        string port = args[0];
        var bytes = args[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(h => Convert.ToByte(h, 16)).ToArray();
        byte cmd = bytes[0];
        var frame = CommandFrame.Build(cmd, bytes.AsSpan(1));
        Console.WriteLine("发送: " + Convert.ToHexString(frame));
        using var transport = new SerialTransport(port);
        transport.Open();
        using var session = new LaserSession(transport);
        await session.ConnectAsync(1500);
        session.Send(cmd, bytes.AsSpan(1));
        await Task.Delay(500);
        var st = session.LatestStatus;
        Console.WriteLine(st == null ? "无状态帧返回" : "最新状态: " + st);
        return 0;
    }

    private static int CmdDecode(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("用法: decode <28字节hex>"); return 2; }
        var raw = Convert.FromHexString(string.Concat(args).Replace(" ", ""));
        try
        {
            var st = StatusFrame.Parse(raw);
            Console.WriteLine(st);
            Console.WriteLine($"原始字段: {Convert.ToHexString(raw)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("解码失败: " + ex.Message);
            return 1;
        }
    }

    private static async Task<int> CmdSelfTest()
    {
        Console.WriteLine("== 虚拟设备自检 ==");
        using var dev = new VirtualLaserDevice();
        using var session = new LaserSession(dev.HostTransport);
        var st = await session.ConnectAsync(2000);
        if (st == null) { Console.WriteLine("FAIL: 连接失败"); return 1; }
        Console.WriteLine($"连接成功: {st}");

        var mask = new RasterMask(160, 100);
        for (int y = 10; y < 90; y++)
            for (int x = 10; x < 150; x++)
                mask[x, y] = ((x + y) % 7) == 0;
        var pts = Enumerable.Range(0, 400).Select(i => new PixelPoint(500 + i, 600 + (i % 50))).ToArray();
        var spec = new JobSpec
        {
            Raster = new RasterJob { Mask = mask, CenterX = 800, CenterY = 750, Power = 100, Speed = 10 },
            Vector = new VectorJob { Points = pts, CenterX = 810, CenterY = 760, Width = 400, Height = 50, Power = 100, Speed = 10 },
            RepeatCount = 1,
        };
        var prepared = JobPacketizer.Prepare(spec);
        Console.WriteLine($"任务缓冲 {prepared.Buffer.Length} 字节，{prepared.TotalPackets} 包，清 {prepared.Header.FlashSectorCount} 个扇区");
        dev.DropNextDataPackets = 1; // 故意丢 1 包验证重发

        var sw = Stopwatch.StartNew();
        await session.StartJobAsync(spec, new Progress<JobProgress>(p =>
        {
            if (p.Phase == JobPhase.SendingData && p.Percent % 25 == 0) Console.WriteLine($"  下发 {p.Percent}%");
        }));
        Console.WriteLine($"下发完成 {sw.ElapsedMilliseconds}ms，设备收齐: {dev.ReceivedData.AsSpan().SequenceEqual(prepared.Buffer)}，数据校验错: {dev.ChecksumErrors}");

        var final = await session.WaitForCompletionAsync(new Progress<JobProgress>(p =>
        {
            if (p.Phase is JobPhase.Engraving or JobPhase.Completed) Console.WriteLine($"  {p.Phase} {p.Percent}%");
        }), 5000);
        Console.WriteLine($"结束: {final}");
        Console.WriteLine("结果: " + (dev.ReceivedData.AsSpan().SequenceEqual(prepared.Buffer) && dev.StartCount == 1 ? "PASS" : "FAIL"));
        return 0;
    }
}
