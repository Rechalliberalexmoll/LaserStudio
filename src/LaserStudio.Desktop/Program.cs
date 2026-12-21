using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LaserStudio.Core.Job;
using LaserStudio.Core.Protocol;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using QRCoder;

namespace LaserStudio.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => MainForm.Log("ThreadException: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => MainForm.Log("UnhandledException: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { MainForm.Log("UnobservedTask: " + e.Exception); e.SetObserved(); };
        ApplicationConfiguration.Initialize();
        MainForm.Log("Process start pid=" + Environment.ProcessId);
        Application.Run(new MainForm());
        MainForm.Log("Application.Run returned (clean exit)");
    }
}

internal sealed class MainForm : Form
{
    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "laserstudio_host.log");
    internal static void Log(string msg)
    {
        try { File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {msg}\r\n"); } catch { }
    }

    private const string VirtualHost = "laserstudio.local";
    private readonly WebView2 _web = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 70 };
    private LaserSession? _session;
    private SerialTransport? _transport;
    private CancellationTokenSource? _jobCts;
    private Task? _jobTask;                       // 当前任务下发流程（0x64→0x65→0x10）
    private readonly SemaphoreSlim _jobGate = new(1, 1); // 串行化任务启动，防止并发下发
    private int _jobGen;                          // 任务代数：区分“用户中止”与“被新任务替代”
    private string _port = "";
    private int _devW = 1600, _devH = 1520;
    private bool _ready;
    private long _lastReloadTick;
    private RemoteServer? _remote;
    private string[] _remoteUrls = Array.Empty<string>();
    private object? _connectedPayload;
    private string _lastStatusJson = "";
    private long _lastStatusAt;                  // 最后一次收到状态帧的时间（用于断线检测）
    private volatile bool _reconnecting;         // 自动重连进行中
    private const int StatusTimeoutMs = 3000;    // 超过 3 秒无状态帧视为断线
    private const int ReconnectRetryMs = 2000;   // 自动重连失败后的重试间隔

    public MainForm()
    {
        Text = "LaserStudio v1.1.0 · 激光雕刻机";
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "LaserStudio.ico");
            if (File.Exists(ico)) Icon = new Icon(ico);
        }
        catch { /* 图标缺失不影响主程序 */ }
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1024, 720);
        // 用户以「窗口截图可见框」为准：截图尺寸 = 外框 - 16×9。
        // 目标截图 1831×970 → 外框 1847×979（客户区 1831×940）
        Size = new Size(1847, 979);
        BackColor = Color.FromArgb(7, 10, 15);
        KeyPreview = true;
        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(7, 10, 15);
        Controls.Add(_web);
        Load += async (_, _) => await InitWebAsync();
        Log("MainForm Load; BaseDir=" + AppContext.BaseDirectory);
        FormClosing += (_, e) => { Log($"FormClosing reason={e.CloseReason}"); Disconnect(); try { _remote?.Dispose(); } catch { } };
        _poll.Tick += (_, _) =>
        {
            if (_session != null && _ready)
            {
                try { _session.Send(Proto.CmdQuery); }
                catch { /* 发送失败交给下面的超时检测处理 */ }
                // 断线检测：电脑睡眠唤醒后串口失效，长时间收不到状态帧即判定断开
                if (_lastStatusAt > 0 && Environment.TickCount64 - _lastStatusAt > StatusTimeoutMs)
                {
                    Log("status timeout -> disconnected, auto reconnect");
                    HandleUnexpectedDisconnect();
                }
            }
        };
        HandleCreated += (_, _) => TryEnableDarkTitleBar();
    }

    private void TryEnableDarkTitleBar()
    {
        try
        {
            int dark = 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20
            DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private async Task InitWebAsync()
    {
        try
        {
            string uiDir = Path.Combine(AppContext.BaseDirectory, "ui");
            if (!File.Exists(Path.Combine(uiDir, "index.html")))
            {
                MessageBox.Show("找不到界面资源目录：\r\n" + uiDir, "LaserStudio", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            StartRemote(uiDir);
            string userData = Path.Combine(Path.GetTempPath(), "LaserStudioWebView2");
            Directory.CreateDirectory(userData);
            // 不开 --enable-logging：它会让 msedgewebview2.exe 弹出日志控制台窗口
            var options = new CoreWebView2EnvironmentOptions($"--no-sandbox --disable-gpu");
            var env = await CoreWebView2Environment.CreateAsync(null, userData, options);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(VirtualHost, uiDir, CoreWebView2HostResourceAccessKind.Allow);
            core.WebMessageReceived += OnWebMessage;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.NavigationCompleted += (_, args) => Log($"NavigationCompleted ok={args.IsSuccess} err={args.WebErrorStatus}");
            core.ProcessFailed += (_, args) =>
            {
                string extra = "";
                try { extra = $" reason={args.Reason} exit=0x{args.ExitCode:X}"; } catch { }
                Log($"ProcessFailed kind={args.ProcessFailedKind}{extra}");
                // 只有渲染进程挂了才需要重载页面；utility 进程退出由 Chromium 自行拉起，重载反而会造成风暴
                bool needReload = args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited
                               || args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                               || args.ProcessFailedKind == CoreWebView2ProcessFailedKind.FrameRenderProcessExited;
                if (needReload && Environment.TickCount64 - _lastReloadTick > 3000)
                {
                    _lastReloadTick = Environment.TickCount64;
                    try
                    {
                        if (IsHandleCreated && !IsDisposed)
                            BeginInvoke(() => { try { Log("ProcessFailed -> reload web UI"); core.Reload(); } catch (Exception ex) { Log("Reload failed: " + ex.Message); } });
                    }
                    catch { }
                }
            };
            core.Navigate($"https://{VirtualHost}/index.html");
            _ready = true;
            Log("Navigate called; uiDir=" + uiDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show("WebView2 初始化失败：\r\n" + ex.Message + "\r\n\r\n请确认系统已安装 WebView2 Runtime。", "LaserStudio", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void StartRemote(string uiDir)
    {
        try
        {
            _remote = new RemoteServer(uiDir);
            _remote.OnText = OnRemoteText;
            _remote.Start();
            _remoteUrls = RemoteServer.GetLanUrls();
            Log("Remote URLs: " + string.Join(", ", _remoteUrls));
        }
        catch (Exception ex) { Log("Remote init failed: " + ex.Message); }
    }

    private void OnRemoteText(RemoteClient client, string text)
    {
        try { _ = HandleCommandAsync(text, client); }
        catch (Exception ex) { Log("OnRemoteText error: " + ex.Message); }
    }

    private static string QrDataUrl(string url)
    {
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
            byte[] png = new PngByteQRCode(data).GetGraphic(6);
            return "data:image/png;base64," + Convert.ToBase64String(png);
        }
        catch { return ""; }
    }

    private void Post(object payload, bool broadcast = true)
    {
        if (!_ready) return;
        try
        {
            string json = JsonSerializer.Serialize(payload);
            bool isStatus = json.StartsWith("{\"type\":\"status\"");
            if (isStatus) _lastStatusJson = json;
            else Log("POST " + (json.Length > 160 ? json.Substring(0, 160) + "…" : json));
            if (IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                if (!IsHandleCreated) return;
                try { BeginInvoke(() => { try { if (!IsDisposed) _web.CoreWebView2?.PostWebMessageAsJson(json); } catch { } }); }
                catch (InvalidOperationException) { }
            }
            else _web.CoreWebView2?.PostWebMessageAsJson(json);
            if (broadcast) _remote?.Broadcast(json);
        }
        catch (Exception ex) { try { Log("Post error: " + ex.Message); } catch { } }
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try { await HandleCommandAsync(e.WebMessageAsJson, null); }
        catch (Exception ex) { Log("OnWebMessage error: " + ex); }
    }

    private async Task HandleCommandAsync(string jsonText, RemoteClient? from)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(jsonText); }
        catch { return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cmd", out var cmdEl)) return;
            string cmd = cmdEl.GetString() ?? "";
            Log((from == null ? "RECV " : "RECV(remote) ") + "cmd=" + cmd + (root.TryGetProperty("port", out var pv) ? " port=" + pv.GetString() : ""));
            switch (cmd)
            {
                case "hello":
                    if (from != null) SendHelloToRemote(from);
                    else Post(BuildHello(false), broadcast: false);
                    break;
                case "connect":
                    if (from != null && _connectedPayload != null)
                    {
                        // 桌面端已持有串口会话：直接同步当前连接与状态，不重复开串口
                        from.SendText(JsonSerializer.Serialize(_connectedPayload));
                        if (_lastStatusJson.Length > 0) from.SendText(_lastStatusJson);
                        break;
                    }
                    string port = root.TryGetProperty("port", out var p) ? (p.GetString() ?? "") : "";
                    _reconnecting = false;   // 手动连接：取消自动重连循环，避免竞争
                    await ConnectAsync(port);
                    break;
                case "disconnect":
                    if (from != null) { from.SendText("{\"type\":\"disconnected\"}"); break; }
                    _reconnecting = false;   // 手动断开：取消自动重连
                    Disconnect();
                    Post(new { type = "disconnected" });
                    break;
                case "frame":
                    if (_session != null)
                    {
                        int cx = root.GetProperty("cx").GetInt32();
                        int cy = root.GetProperty("cy").GetInt32();
                        int w = root.GetProperty("w").GetInt32();
                        int h = root.GetProperty("h").GetInt32();
                        _session.PreviewBox(cx, cy, w, h);
                    }
                    break;
                case "stopFrame":
                    try { _session?.StopPreview(); } catch { }
                    break;
                case "home":
                    try { _session?.BackToOrigin(); } catch { }
                    break;
                case "jogTo":
                    if (_session != null)
                    {
                        int x = Math.Clamp(root.GetProperty("x").GetInt32(), 0, _devW - 1);
                        int y = Math.Clamp(root.GetProperty("y").GetInt32(), 0, _devH - 1);
                        _session.MoveTo(x, y);
                    }
                    break;
                case "estop":
                    // 中止：停止预览/雕刻并取消任务下发。设备端旧任务由 0x07 终止。
                    try { _session?.StopPreview(); _session?.Stop(); _jobCts?.Cancel(); } catch { }
                    break;
                case "pause":
                    try { _session?.Pause(); } catch { }   // 0x08
                    break;
                case "resume":
                    try { _session?.Resume(); } catch { } // 0x09
                    break;
                case "startJob":
                    await HandleStartJobAsync(root);
                    break;
                case "repeat":
                    // 重复上次雕刻：设备 Flash 里已存任务，只发 0x10 让它重跑（等同按设备上的开始键）
                    try
                    {
                        _jobCts?.Cancel();  // 清掉可能残留的旧任务状态
                        _session?.Send(Proto.CmdStart);
                        Post(new { type = "jobDone" });   // 通知 UI 结束"任务下发中"
                    }
                    catch (Exception ex) { Log("repeat error: " + ex.Message); Post(new { type = "jobError", message = ex.Message }); }
                    break;
                case "resolveShortcut":
                    // 解析 Windows .lnk 快捷方式：读其指向的目标 SVG/DXF/图片内容并回传（只发本机 WebView）
                    try
                    {
                        string b64 = root.TryGetProperty("data", out var sd) ? (sd.GetString() ?? "") : "";
                        byte[] lnk = Convert.FromBase64String(b64);
                        string? target = ResolveShortcutTarget(lnk);
                        if (target == null || !File.Exists(target))
                        {
                            Post(new { type = "shortcutError", message = target == null ? "无法解析快捷方式目标" : "快捷方式指向的文件不存在：" + target }, broadcast: false);
                        }
                        else
                        {
                            var bytes = File.ReadAllBytes(target);
                            string name = Path.GetFileName(target);
                            Post(new { type = "shortcutResolved", name, target, data = Convert.ToBase64String(bytes) }, broadcast: false);
                        }
                    }
                    catch (Exception ex) { Post(new { type = "shortcutError", message = ex.Message }, broadcast: false); }
                    break;
                case "copy":
                    try { Clipboard.SetText(root.TryGetProperty("text", out var tx) ? (tx.GetString() ?? "") : ""); } catch { }
                    break;
                case "saveText":
                    {
                        // 保存项目文本：弹出原生「另存为」对话框（桌面 WebView2 前端专用；其余端走浏览器下载）
                        string name = root.TryGetProperty("name", out var np) ? (np.GetString() ?? "project.lzp") : "project.lzp";
                        string text = root.TryGetProperty("text", out var tps) ? (tps.GetString() ?? "") : "";
                        try
                        {
                            using var dlg = new SaveFileDialog();
                            dlg.FileName = name;
                            dlg.Filter = "LaserStudio 项目 (*.lzp)|*.lzp|所有文件 (*.*)|*.*";
                            dlg.DefaultExt = "json";
                            if (dlg.ShowDialog(this) == DialogResult.OK)
                            {
                                File.WriteAllText(dlg.FileName, text, new UTF8Encoding(false));
                                Post(new { type = "fileSaved", ok = true, path = dlg.FileName }, broadcast: false);
                            }
                            else Post(new { type = "fileSaved", ok = false, canceled = true }, broadcast: false);
                        }
                        catch (Exception ex)
                        {
                            Log("saveText error: " + ex.Message);
                            Post(new { type = "fileSaved", ok = false, error = ex.Message }, broadcast: false);
                        }
                        break;
                    }
            }
        }
    }

    /// <summary>接收 UI 烘焙好的任务数据并下发。两种模式：raster=1bpp 栅格位图（逐行出光）；
    /// vector=轮廓点流（含 30000/50000 断笔哨兵，与原 PC/安卓端约定一致）。</summary>
    private async Task HandleStartJobAsync(JsonElement root)
    {
        if (_session == null || !_ready) { Post(new { type = "jobError", message = "设备未连接" }); return; }

        // 开始新任务先中止旧任务（正在下发的、设备端雕刻中的、已暂停的都算），
        // 否则暂停后开新任务会卡在“设备忙”，旧任务还挂在设备上。
        int gen = Interlocked.Increment(ref _jobGen);
        try { _jobCts?.Cancel(); } catch { }
        await _jobGate.WaitAsync();
        try
        {
            await AbortCurrentJobAsync();

            int power = root.GetProperty("power").GetInt32();
            int speed = root.GetProperty("speed").GetInt32();
            int repeat = root.GetProperty("repeat").GetInt32();
            JobSpec spec;

            if (root.TryGetProperty("points", out var ptsEl) && ptsEl.ValueKind == JsonValueKind.Array)
            {
                // 描边切割（矢量模式）：扁平点流 [x0,y0,x1,y1,...]，含 30000/50000 断笔哨兵
                int w = root.GetProperty("w").GetInt32();
                int h = root.GetProperty("h").GetInt32();
                int cx = root.GetProperty("cx").GetInt32();
                int cy = root.GetProperty("cy").GetInt32();
                var flat = ptsEl.EnumerateArray().Select(e => e.GetInt32()).ToArray();
                if (flat.Length < 4 || flat.Length % 2 != 0)
                    throw new ArgumentException($"矢量点流长度非法 {flat.Length}");
                var pts = new List<PixelPoint>(flat.Length / 2);
                for (int i = 0; i + 1 < flat.Length; i += 2)
                    pts.Add(new PixelPoint(Math.Clamp(flat[i], 0, 65535), Math.Clamp(flat[i + 1], 0, 65535)));
                spec = new JobSpec
                {
                    Vector = new VectorJob
                    {
                        Points = pts, CenterX = cx, CenterY = cy, Width = w, Height = h,
                        Power = Math.Clamp(power, 0, 100), Speed = Math.Clamp(speed, 0, 100),
                    },
                    RepeatCount = Math.Clamp(repeat, 1, 127),
                };
                Log($"startJob vector points={pts.Count} bbox={w}x{h} cx={cx} cy={cy} power={power} speed={speed} repeat={repeat}");
            }
            else
            {
                int w = root.GetProperty("w").GetInt32();
                int h = root.GetProperty("h").GetInt32();
                int cx = root.GetProperty("cx").GetInt32();
                int cy = root.GetProperty("cy").GetInt32();
                string b64 = root.GetProperty("raster").GetString() ?? "";
                byte[] raster = Convert.FromBase64String(b64);
                int bpr = (w + 7) / 8;
                if (w <= 0 || h <= 0 || w > 4096 || h > 4096)
                    throw new ArgumentException($"栅格尺寸非法 {w}x{h}");
                if (raster.Length < bpr * h)
                    throw new ArgumentException($"栅格数据不足：期望 {bpr * h} 字节，实收 {raster.Length}");

                var mask = RasterMask.Unpack(raster, w, h);
                spec = new JobSpec
                {
                    Raster = new RasterJob
                    {
                        Mask = mask, CenterX = cx, CenterY = cy,
                        Power = Math.Clamp(power, 0, 100), Speed = Math.Clamp(speed, 0, 100),
                    },
                    RepeatCount = Math.Clamp(repeat, 1, 127),
                };
                Log($"startJob raster={w}x{h} bytes={raster.Length} cx={cx} cy={cy} power={power} speed={speed} repeat={repeat}");
            }

            _jobCts = new CancellationTokenSource();
            var token = _jobCts.Token;
            var progress = new Progress<JobProgress>(p =>
            {
                string phase = p.Phase switch
                {
                    JobPhase.Erasing => "erasing",
                    JobPhase.SendingData => "sending",
                    _ => p.Phase.ToString().ToLowerInvariant(),
                };
                Post(new { type = "jobProgress", phase, percent = p.Percent, packet = p.PacketSeq, total = p.TotalPackets });
            });
            var task = _session.StartJobAsync(spec, progress, token);
            _jobTask = task;
            await task;
            Post(new { type = "jobDone" });
        }
        catch (OperationCanceledException)
        {
            // 被更新的任务替代时静默；用户点「中止」（代数未变）时给出提示
            if (gen == Volatile.Read(ref _jobGen))
                Post(new { type = "jobError", message = "任务已取消" });
        }
        catch (Exception ex)
        {
            Log("startJob error: " + ex);
            Post(new { type = "jobError", message = ex.Message });
        }
        finally
        {
            _jobGate.Release();
        }
    }

    /// <summary>中止当前任务：取消进行中的下发，向设备发停止帧（0x06/0x07）
    /// 终止雕刻中/已暂停的旧任务，并等设备回到空闲。开始新任务前调用。</summary>
    private async Task AbortCurrentJobAsync()
    {
        try { _jobCts?.Cancel(); } catch { }
        var prev = _jobTask;
        if (prev != null)
        {
            try { await Task.WhenAny(prev, Task.Delay(3000)); } catch { }
            _jobTask = null;
        }
        try { _session?.StopPreview(); _session?.Stop(); } catch { }
        if (_session != null)
        {
            // 与 StartJobAsync 的空闲判据一致：非雕刻、非暂停
            try { await _session.WaitStatusAsync(s => !s.IsEngraving && !s.IsPaused, 3000); } catch { }
        }
    }

    /// <summary>从 .lnk (Shell Link) 二进制中提取目标文件路径。
    /// 依次尝试：UTF-16LE 字符串中的绝对路径、LinkInfo 中的本地路径、ANSI 字符串中的绝对路径。</summary>
    private static string? ResolveShortcutTarget(byte[] lnk)
    {
        if (lnk == null || lnk.Length < 20) return null;
        var candidates = new List<string>();
        // 1) UTF-16LE：扫描所有以盘符开头的绝对路径子串
        try
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i + 1 < lnk.Length; i += 2)
            {
                char c = BitConverter.ToChar(lnk, i);
                if (c >= 0x20 && c != 0x7f) sb.Append(c);
                else { if (sb.Length > 4) candidates.Add(sb.ToString()); sb.Clear(); }
            }
            if (sb.Length > 4) candidates.Add(sb.ToString());
        }
        catch { }
        // 2) ANSI/Latin1 字符串
        try
        {
            var sb = new System.Text.StringBuilder();
            foreach (byte b in lnk)
            {
                if (b >= 0x20 && b != 0x7f) sb.Append((char)b);
                else { if (sb.Length > 4) candidates.Add(sb.ToString()); sb.Clear(); }
            }
            if (sb.Length > 4) candidates.Add(sb.ToString());
        }
        catch { }
        string[] exts = { ".svg", ".dxf", ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };
        // 收集所有候选串（含被 ' ; 连接的一整串），先直接找"绝对路径 + 扩展名"
        string all = string.Join("\n", candidates);
        foreach (var ext in exts)
        {
            // 直接匹配带扩展名的绝对路径（可能含空格，如 "build project"）
            // 盘符开头、以扩展名结尾的一段（允许空格与前导路径）
            var direct = System.Text.RegularExpressions.Regex.Match(all,
                @"[A-Za-z]:\\[^\r\n;'\x00]*?" + ext.Replace(".", "\\.") + @"(?=$|[;'\r\n\x00])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (direct.Success) return direct.Value.Replace('/', '\\');
        }
        // .lnk 常见布局：目标文件名(相对路径) + 工作目录(绝对路径, 无文件名)。
        // 取"带扩展名的文件名" + "绝对路径目录" 拼接。
        string? fileName = null, workDir = null;
        foreach (var ext in exts)
        {
            var fm = System.Text.RegularExpressions.Regex.Match(all,
                @"([^\\/:;'\r\n\x00]*" + ext.Replace(".", "\\.") + @")(?=$|[;'\r\n\x00])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (fm.Success) { fileName = fm.Groups[1].Value; break; }
        }
        var wm = System.Text.RegularExpressions.Regex.Match(all, @"[A-Za-z]:\\[^\r\n;'\x00]*", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (wm.Success) workDir = wm.Value.TrimEnd('\\', '/');
        if (fileName != null && workDir != null)
        {
            // 若文件名其实是相对路径（含 ..），取末段文件名
            string leaf = fileName.Replace('/', '\\').Split('\\').Last();
            if (leaf.IndexOf('.') > 0) return workDir + "\\" + leaf;
        }
        return null;
    }

    private static (string[] ports, string def) ListPorts()
    {
        string[] ports;
        try { ports = SerialTransport.ListPorts(); } catch { ports = Array.Empty<string>(); }
        string def = ports.Contains("COM10") ? "COM10" : (ports.FirstOrDefault() ?? "");
        return (ports, def);
    }

    private object BuildHello(bool shared)
    {
        var (ports, def) = ListPorts();
        object remote = _remoteUrls.Select(u => new { url = u, qr = QrDataUrl(u) }).ToArray();
        return new { type = "hello", ports, defaultPort = def, shared, remote };
    }

    private void SendHelloToRemote(RemoteClient client)
    {
        client.SendText(JsonSerializer.Serialize(BuildHello(true)));
        if (_connectedPayload != null)
        {
            client.SendText(JsonSerializer.Serialize(_connectedPayload));
            if (_lastStatusJson.Length > 0) client.SendText(_lastStatusJson);
        }
    }

    private async Task ConnectAsync(string port)
    {
        Disconnect();
        if (string.IsNullOrWhiteSpace(port)) { Post(new { type = "error", message = "请选择串口" }); return; }
        if (!SerialTransport.ListPorts().Contains(port)) { Post(new { type = "error", message = $"未找到串口 {port}" }); return; }
        string lastErr = "";
        foreach (int baud in new[] { 921600, 115200 })
        {
            SerialTransport? t = null;
            LaserSession? s = null;
            try
            {
                StatusFrame? st = null;
                // 串口打开/握手可能阻塞（蓝牙 SPP 打开失败时要等约 25 秒），放到后台线程，避免卡住界面
                await Task.Run(async () =>
                {
                    t = new SerialTransport(port, baud);
                    t.Open();
                    s = new LaserSession(t);
                    s.StatusUpdated += OnStatus;
                    st = await s.ConnectAsync(2500).ConfigureAwait(false);
                }).ConfigureAwait(true);
                if (st == null) { lastErr = $"{port}@{baud} 无状态帧响应"; s!.Dispose(); t!.Dispose(); continue; }
                _session = s!; _transport = t!; _port = port;
                var ok = st!;
                _devW = ok.WorkWidthMm * (int)Math.Round(1.0 / ok.PixelSizeMm);
                _devH = ok.WorkHeightMm * (int)Math.Round(1.0 / ok.PixelSizeMm);
                _poll.Start();
                _connectedPayload = new
                {
                    type = "connected",
                    port,
                    baud,
                    device = new
                    {
                        w = ok.WorkWidthMm, h = ok.WorkHeightMm, mmPerPx = ok.PixelSizeMm,
                        fw = ok.SoftwareVersion, hw = ok.HardwareVersion, machine = ok.MachineType, devtype = ok.DeviceType
                    }
                };
                Post(_connectedPayload);
                OnStatus(ok);
                return;
            }
            catch (Exception ex)
            {
                lastErr = ex.Message;
                try { s?.Dispose(); t?.Dispose(); } catch { }
            }
        }
        Post(new { type = "error", message = $"连接 {port} 失败：{lastErr}" });
    }

    private void Disconnect()
    {
        _poll.Stop();
        _connectedPayload = null;
        _lastStatusJson = "";
        _lastStatusAt = 0;
        try { _session?.StatusUpdated -= OnStatus; _session?.Dispose(); } catch { }
        try { _transport?.Dispose(); } catch { }
        _session = null; _transport = null;
    }

    // 意外断线（睡眠唤醒/串口失效）：通知 UI 清理卡死状态，并后台自动重连
    private void HandleUnexpectedDisconnect()
    {
        if (_reconnecting) return;
        _reconnecting = true;
        string port = _port;
        Log($"HandleUnexpectedDisconnect port={port}");
        Disconnect();
        Post(new { type = "disconnected" });   // UI 清掉"任务下发中/雕刻中"等卡死状态
        if (string.IsNullOrWhiteSpace(port)) { _reconnecting = false; return; }
        _ = Task.Run(async () =>
        {
            int attempt = 0;
            while (_reconnecting && attempt < 10)
            {
                attempt++;
                Log($"auto reconnect attempt {attempt} port={port}");
                try
                {
                    await ConnectAsync(port).ConfigureAwait(false);
                    if (_session != null && _ready) { Log("auto reconnect OK"); break; }
                }
                catch (Exception ex) { Log("auto reconnect err: " + ex.Message); }
                await Task.Delay(ReconnectRetryMs).ConfigureAwait(false);
            }
            _reconnecting = false;
        });
    }

    private void OnStatus(StatusFrame st)
    {
        _lastStatusAt = Environment.TickCount64;
        _devW = (int)Math.Round(st.WorkWidthMm / st.PixelSizeMm);
        _devH = (int)Math.Round(st.WorkHeightMm / st.PixelSizeMm);
        Post(new
        {
            type = "status",
            st = new
            {
                x = st.RawX, y = st.RawY, flags1 = (int)st.Flags1, flags2 = (int)st.Flags2,
                progress = (int)st.ProgressRaw, power = (int)st.PowerRaw, speed = (int)st.StandbyRaw,
                seq = st.PacketSeq, w_mm = st.WorkWidthMm, h_mm = st.WorkHeightMm,
                mmPerPx = st.PixelSizeMm, machine = (int)st.MachineType, devtype = (int)st.DeviceType,
                fw = st.SoftwareVersion, hw = (int)st.HardwareVersion
            }
        });
    }
}
