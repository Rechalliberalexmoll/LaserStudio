using System.Diagnostics;
using LaserStudio.Core.Job;

namespace LaserStudio.Core.Protocol;

public enum JobPhase
{
    Idle,
    Erasing,
    SendingData,
    Engraving,
    Paused,
    Completed,
    Stopped,
}

public sealed record JobProgress(JobPhase Phase, int Percent, int PacketSeq, int TotalPackets);

/// <summary>
/// 设备会话：串口/回环上的帧编解码 + 状态帧推送 + 任务下发状态机。
/// 协议层完全按原软件（She_bei / mainJFrame.diao_ke）行为复刻。
/// </summary>
public sealed class LaserSession : IDisposable
{
    private readonly ITransport _transport;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _readerThread;
    private readonly object _sync = new();
    private readonly List<byte> _rx = new();
    private StatusFrame? _latest;
    private long _statusCount;
    private volatile bool _running = true;

    public LaserSession(ITransport transport)
    {
        _transport = transport;
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "LaserSession.Reader" };
        _readerThread.Start();
    }

    /// <summary>同一数据包等待设备确认/请求的超时（毫秒），超时后重发。原实现为 250×10ms=2.5s，重做版缩短以降低丢包等待。</summary>
    public int ResendTimeoutMs { get; set; } = 400;

    /// <summary>任务头 0x64 等待设备进入「等待数据包」的总超时（毫秒）。</summary>
    public int HeaderTimeoutMs { get; set; } = 10000;

    /// <summary>数据下发整体超时基数（毫秒）；实际上限 = 基数 + 包数×每包超时。</summary>
    public int SendTimeoutPerPacketMs { get; set; } = 1500;

    public event Action<StatusFrame>? StatusUpdated;

    public StatusFrame? LatestStatus { get { lock (_sync) return _latest; } }
    public long StatusFrameCount { get { lock (_sync) return _statusCount; } }
    public bool IsOpen => _transport.IsOpen;

    public void Open() => _transport.Open();
    public void Close() { try { _transport.Close(); } catch { } }

    public void Dispose()
    {
        _running = false;
        _cts.Cancel();
        try { _transport.Dispose(); } catch { }
        if (!_readerThread.Join(500)) { /* 后台线程不阻塞退出 */ }
        _cts.Dispose();
    }

    private void ReadLoop()
    {
        var buf = new byte[512];
        while (_running)
        {
            bool got = false;
            try
            {
                int avail = _transport.BytesAvailable;
                while (avail > 0)
                {
                    int n = _transport.Read(buf);
                    if (n <= 0) break;
                    lock (_sync)
                    {
                        for (int i = 0; i < n; i++) _rx.Add(buf[i]);
                        ParseLocked();
                    }
                    got = true;
                    avail = _transport.BytesAvailable;
                }
            }
            catch { /* 断开/关闭：继续轮询，由上层决定重连 */ }
            if (!got) Thread.Sleep(2);
        }
    }

    private void ParseLocked()
    {
        while (_rx.Count > 0)
        {
            int consumed = StatusFrame.TryParse(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_rx), out var frame);
            if (consumed == 0) break;
            _rx.RemoveRange(0, Math.Min(consumed, _rx.Count));
            if (frame != null)
            {
                _latest = frame;
                _statusCount++;
                try { StatusUpdated?.Invoke(frame); } catch { }
            }
        }
    }

    // ───────────────────────── 基础收发 ─────────────────────────

    public void Send(byte cmd, ReadOnlySpan<byte> payload = default)
    {
        _transport.Write(CommandFrame.Build(cmd, payload));
    }

    public void SendFrame(byte[] frame) => _transport.Write(frame);

    /// <summary>等待满足条件的状态帧；requireFresh=true 时必须等待调用之后新到的帧。</summary>
    public async Task<StatusFrame?> WaitStatusAsync(Func<StatusFrame, bool> predicate, int timeoutMs, CancellationToken ct = default, bool requireFresh = false)
    {
        long start = StatusFrameCount;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds <= timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var st = LatestStatus;
            bool fresh = !requireFresh || StatusFrameCount > start;
            if (st != null && fresh && predicate(st)) return st;
            await Task.Delay(2, ct).ConfigureAwait(false);
        }
        return null;
    }

    // ───────────────────────── 会话控制 ─────────────────────────

    /// <summary>发查询并等待状态帧（连接握手）。</summary>
    public async Task<StatusFrame?> ConnectAsync(int timeoutMs = 3000, CancellationToken ct = default)
    {
        if (!_transport.IsOpen) _transport.Open();
        Send(Proto.CmdQuery);
        var st = await WaitStatusAsync(_ => true, timeoutMs, ct, requireFresh: true).ConfigureAwait(false);
        if (st == null) return null;
        // 连上后让设备回到空闲态并同步一次最新状态
        var idle = await WaitStatusAsync(s => s.State is Proto.StateIdle or Proto.StateBusy, 1000, ct).ConfigureAwait(false);
        return idle ?? st;
    }

    public Task<StatusFrame?> QueryAsync(int timeoutMs = 1000, CancellationToken ct = default)
    {
        Send(Proto.CmdQuery);
        return WaitStatusAsync(_ => true, timeoutMs, ct, requireFresh: true);
    }

    public void Pause() => Send(Proto.CmdPause);
    public void Resume() => Send(Proto.CmdResume);
    public void Stop() => Send(Proto.CmdStop);
    public void ResetDevice() => Send(Proto.CmdReset);
    public void ClearFlash() => Send(Proto.CmdClearFlash, new byte[] { 0, 0x73 });
    public void EnterIap() => Send(Proto.CmdEnterIap);
    public void SetRotary(bool on) => Send(on ? Proto.CmdRotaryOn : Proto.CmdRotaryOff);
    public void SetLaser1064(bool on) => Send(on ? Proto.CmdLaser1064On : Proto.CmdLaser1064Off);
    /// <summary>
    /// 设置功率与速度（界面速度 0~100，越大越快）。协议 0x0B 负载为 [功率, 100-速度]（第二个字节是固件侧“深度”，
    /// 与原 APK IssuedData.depthPower 一致：深度字节 = 100 - 显示速度）。
    /// </summary>
    public void SetPowerSpeed(int power, int speedPercent) => Send(Proto.CmdSetPowerSpeed, new byte[] { (byte)Clamp(power, 0, 100), (byte)Clamp(100 - speedPercent, 0, 100) });
    public void SetWeakPrecision(int weakLight0To200, int precision0To2) => Send(Proto.CmdSetWeakPrecision, new byte[] { (byte)Clamp(weakLight0To200, 0, 200), (byte)Clamp(precision0To2, 0, 2) });
    public void PreviewBox(int centerX, int centerY, int width, int height) => Send(Proto.CmdPreviewOn, JobPacketizer.EncodePreviewBox(centerX, centerY, width, height));
    public void StopPreview() => Send(Proto.CmdPreviewOff);
    public void Simulate(IReadOnlyList<PixelPoint> points) => Send(Proto.CmdSimulatePoints, JobPacketizer.EncodePoints(points));

    // APK 新版命令（Engraver v1.1.2 验证了命令字与负载格式）
    /// <summary>中心定位：激光头按区域中心点走十字（startCenterLocation，命令 0x05）。</summary>
    public void CenterLocation(int centerX, int centerY, int width, int height) => Send(Proto.CmdCenterLocation, JobPacketizer.EncodePreviewBox(centerX, centerY, width, height));
    /// <summary>
    /// 绝对移动到设备像素坐标（命令 0x0E，负载 4 字节大端 xH xL yH yL）。真机实测：无排队，
    /// 移动中新目标被忽略；坐标原点左上角。注意：只发 2 字节会被当 X 高位，切勿使用。
    /// </summary>
    public void MoveTo(int x, int y) => Send(Proto.CmdMove, new byte[]
    {
        (byte)((x >> 8) & 0xFF), (byte)(x & 0xFF), (byte)((y >> 8) & 0xFF), (byte)(y & 0xFF)
    });
    /// <summary>回原点/复位位置（backOrigin，命令 0x0F）。</summary>
    public void BackToOrigin() => Send(Proto.CmdBackOrigin);
    /// <summary>开启/关闭智能定位（onSmart/offSmart，命令 0x14/0x15，APK 新增）。</summary>
    public void SetSmartPositioning(bool on) => Send(on ? Proto.CmdSmartOn : Proto.CmdSmartOff);

    // ───────────────────────── 任务下发 ─────────────────────────

    /// <summary>
    /// 下发任务：0x64 任务头（清 Flash）→ 0x65 数据包（设备按状态帧包序号确认/请求重发）→ 0x10 开始。
    /// 返回时设备已开始雕刻。
    /// </summary>
    public async Task StartJobAsync(JobSpec spec, IProgress<JobProgress>? progress = null, CancellationToken ct = default)
    {
        var job = JobPacketizer.Prepare(spec);
        int total = job.TotalPackets;

        // 1. 等设备空闲：真机实测空闲时 state 也报 2（等待数据帧语义只在包序号归零后才可靠），
        //    所以这里只判断「未在雕刻/未暂停」，不要求 state==0。
        var idle = await WaitStatusAsync(s => !s.IsEngraving && !s.IsPaused, 5000, ct).ConfigureAwait(false);
        if (idle == null) throw new TimeoutException("设备忙（正在雕刻或暂停），未能进入空闲状态");

        // 2. 发 0x64 任务头；设备收到后会把包序号清零并进入「等待数据包」。
        //    真机空闲时 state=2 但 seq≠0，因此重发条件用「state==0 或 state==2 且 seq!=0」。
        progress?.Report(new JobProgress(JobPhase.Erasing, 0, 0, total));
        SendFrame(job.HeaderFrame);
        var sw = Stopwatch.StartNew();
        long lastHeader = 0;
        StatusFrame? st;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            st = LatestStatus;
            if (st != null && st.State == Proto.StateWaitingData && st.PacketSeq == 0) break;
            if (st != null && st.State == Proto.StateBusy) { /* 正在擦 Flash，不重发 */ }
            else if (sw.ElapsedMilliseconds - lastHeader >= 250) { SendFrame(job.HeaderFrame); lastHeader = sw.ElapsedMilliseconds; }
            if (sw.ElapsedMilliseconds > HeaderTimeoutMs) throw new TimeoutException("设备未响应任务头（0x64）");
            await Task.Delay(5, ct).ConfigureAwait(false);
        }

        // 3. 逐包下发：设备状态帧里的包序号 = 期望收到的下一包
        progress?.Report(new JobProgress(JobPhase.SendingData, 0, 0, total));
        int lastSent = -1;
        long sentAt = 0;
        long lastProgressReport = -1;
        SendDataPacket(job.Buffer, 0);
        lastSent = 0;
        sentAt = sw.ElapsedMilliseconds;

        var sendTimeout = Stopwatch.StartNew();
        long maxSendMs = Math.Max(15000, total * (long)SendTimeoutPerPacketMs + 10000);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            st = LatestStatus;
            if (st != null)
            {
                // 设备收齐后把包序号推到 total（原逻辑：再调 fa_song(seq) 时 seq*4000 >= 长度 即 fa_wan）
                if (st.PacketSeq >= total) break;
                if (st.State == Proto.StateWaitingData)
                {
                    int want = st.PacketSeq;
                    if (want >= 0 && want < total && want != lastSent)
                    {
                        SendDataPacket(job.Buffer, want);
                        lastSent = want;
                        sentAt = sw.ElapsedMilliseconds;
                    }
                    else if (sw.ElapsedMilliseconds - sentAt > ResendTimeoutMs)
                    {
                        // 原实现：同一包 250 次 * 10ms = 2.5s 超时重发；重做版用 ResendTimeoutMs（默认 400ms）
                        SendDataPacket(job.Buffer, lastSent < 0 ? 0 : lastSent);
                        sentAt = sw.ElapsedMilliseconds;
                    }
                    if (lastSent >= 0)
                    {
                        int pct = (int)((long)lastSent * Proto.MaxDataPacketPayload * 100 / Math.Max(1, job.Buffer.Length));
                        if (pct != lastProgressReport)
                        {
                            lastProgressReport = pct;
                            progress?.Report(new JobProgress(JobPhase.SendingData, Math.Min(99, pct), lastSent, total));
                        }
                    }
                }
            }
            if (sendTimeout.ElapsedMilliseconds > maxSendMs) throw new TimeoutException($"数据下发超时（已发到包 {lastSent}/{total}）");
            await Task.Delay(1, ct).ConfigureAwait(false);
        }

        // 4. 发开始雕刻
        Send(Proto.CmdStart);
        progress?.Report(new JobProgress(JobPhase.SendingData, 100, total, total));
    }

    private void SendDataPacket(byte[] buffer, int seq)
    {
        var chunk = JobPacketizer.Slice(buffer, seq);
        if (chunk.IsEmpty) return;
        _transport.Write(CommandFrame.BuildDataPacket(seq, chunk));
    }

    /// <summary>等雕刻结束：轮询状态帧，进度取状态帧 [15]；结束后返回最终状态。</summary>
    public async Task<StatusFrame?> WaitForCompletionAsync(IProgress<JobProgress>? progress = null, int timeoutMs = 30 * 60 * 1000, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        bool seenEngraving = false;
        int lastPct = -1;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var st = LatestStatus;
            if (st != null)
            {
                if (st.IsEngraving)
                {
                    seenEngraving = true;
                    if (st.IsPaused)
                    {
                        if (lastPct != -2) { lastPct = -2; progress?.Report(new JobProgress(JobPhase.Paused, st.ProgressRaw, 0, 0)); }
                    }
                    else if (st.ProgressRaw != lastPct)
                    {
                        lastPct = st.ProgressRaw;
                        progress?.Report(new JobProgress(JobPhase.Engraving, st.ProgressRaw, 0, 0));
                    }
                }
                else if (seenEngraving || st.ProgressRaw >= 100)
                {
                    progress?.Report(new JobProgress(JobPhase.Completed, 100, 0, 0));
                    return st;
                }
                else if (sw.ElapsedMilliseconds > 1500)
                {
                    // 发了开始但设备没进入雕刻（可能空任务/被停止）
                    break;
                }
            }
            await Task.Delay(10, ct).ConfigureAwait(false);
        }
        return LatestStatus;
    }

    private static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
}
