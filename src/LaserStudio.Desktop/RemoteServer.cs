using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace LaserStudio.Desktop;

/// <summary>
/// 手机/局域网访问入口：内置极简 HTTP 静态文件服务 + WebSocket（单端口 51888），
/// 不需要管理员权限、不依赖 URL ACL，手机浏览器同 Wi-Fi 打开即可复用整套界面并共享桌面端的串口会话。
/// </summary>
internal sealed class RemoteServer : IDisposable
{
    public const int Port = 51888;
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly string _uiDir;
    private readonly string _uiRoot;
    private readonly TcpListener _listener;
    private readonly List<RemoteClient> _clients = new();
    private readonly object _gate = new();
    private volatile bool _stopped;

    /// <summary>收到一条文本消息（JSON），由 MainForm 解析命令。</summary>
    public Action<RemoteClient, string>? OnText;

    public RemoteServer(string uiDir)
    {
        _uiDir = uiDir;
        _uiRoot = Path.GetFullPath(uiDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        _listener = new TcpListener(IPAddress.Any, Port);
    }

    public void Start()
    {
        try
        {
            _listener.Start(64);
        }
        catch (Exception ex)
        {
            MainForm.Log("RemoteServer start failed: " + ex.Message);
            return;
        }
        _ = Task.Run(AcceptLoopAsync);
        MainForm.Log("RemoteServer listening :" + Port);
    }

    public void Broadcast(string json)
    {
        List<RemoteClient> list;
        lock (_gate) list = _clients.Where(c => c.Connected).ToList();
        foreach (var c in list) c.SendText(json);
    }

    public void Dispose()
    {
        _stopped = true;
        try { _listener.Stop(); } catch { }
        List<RemoteClient> list;
        lock (_gate) { list = _clients.ToList(); _clients.Clear(); }
        foreach (var c in list) c.Close();
    }

    /// <summary>挑出手机可访问的本机地址（优先 Wi-Fi / 常见内网段，跳过虚拟网卡）。</summary>
    public static string[] GetLanUrls()
    {
        var list = new List<(int score, string url)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
                if (d.Contains("virtual") || d.Contains("vethernet") || d.Contains("vmware") || d.Contains("vbox") ||
                    d.Contains("hyper-v") || d.Contains("wsl") || d.Contains("tailscale") || d.Contains("zerotier") ||
                    d.Contains("bluetooth") || d.Contains("loopback") || d.Contains("npcap") || d.Contains("tap-")) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.") || ip.StartsWith("127.")) continue;
                    int score = 0;
                    if (d.Contains("wi-fi") || d.Contains("wifi") || d.Contains("wireless") || d.Contains("wlan") || d.Contains("无线")) score += 2;
                    if (d.Contains("ethernet") || d.Contains("以太网")) score += 1;
                    if (ip.StartsWith("192.168.")) score += 2;
                    else if (ip.StartsWith("10.")) score += 1;
                    list.Add((score, $"http://{ip}:{Port}/"));
                }
            }
        }
        catch { }
        return list.OrderByDescending(x => x.score).Select(x => x.url).Distinct().ToArray();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopped)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch { if (_stopped) break; continue; }
            _ = Task.Run(() => HandleConnAsync(c));
        }
    }

    private async Task HandleConnAsync(TcpClient tcp)
    {
        try
        {
            tcp.NoDelay = true;
            using var stream = tcp.GetStream();
            string? header = await ReadHeaderAsync(stream).ConfigureAwait(false);
            if (header == null) { tcp.Close(); return; }
            string[] lines = header.Split("\r\n");
            string[] req = lines[0].Split(' ');
            if (req.Length < 2) { tcp.Close(); return; }
            string target = req[1];

            bool isWs = target.StartsWith("/ws", StringComparison.OrdinalIgnoreCase)
                && lines.Any(l => l.StartsWith("Upgrade:", StringComparison.OrdinalIgnoreCase) && l.Contains("websocket", StringComparison.OrdinalIgnoreCase));
            if (isWs)
            {
                string? key = null;
                foreach (var l in lines)
                {
                    if (l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = l.IndexOf(':');
                        key = l[(idx + 1)..].Trim();
                        break;
                    }
                }
                if (string.IsNullOrEmpty(key)) { await SendHttpAsync(stream, 400, "text/plain", "bad ws request"); return; }

                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WsGuid)));
                string resp = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp)).ConfigureAwait(false);

                var client = new RemoteClient(tcp, stream);
                lock (_gate) _clients.Add(client);
                MainForm.Log("WS client connected; total=" + _clients.Count);
                try { await ReadWsLoopAsync(client).ConfigureAwait(false); }
                catch { }
                finally
                {
                    lock (_gate) _clients.Remove(client);
                    client.Close();
                    MainForm.Log("WS client disconnected; total=" + _clients.Count);
                }
                return;
            }

            // 静态文件
            string path = target;
            int q = path.IndexOf('?');
            if (q >= 0) path = path[..q];
            path = Uri.UnescapeDataString(path);
            if (path == "/" || path.Length == 0) path = "/index.html";
            string full;
            try { full = Path.GetFullPath(Path.Combine(_uiDir, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar))); }
            catch { await SendHttpAsync(stream, 400, "text/plain", "bad path"); return; }
            if (!full.StartsWith(_uiRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                await SendHttpAsync(stream, 404, "text/plain", "not found");
                return;
            }
            byte[] data = await File.ReadAllBytesAsync(full).ConfigureAwait(false);
            await SendHttpAsync(stream, 200, ContentType(full), data).ConfigureAwait(false);
        }
        catch
        {
            try { tcp.Close(); } catch { }
        }
    }

    private static async Task<string?> ReadHeaderAsync(NetworkStream stream)
    {
        var buf = new byte[16384];
        int len = 0;
        while (len < buf.Length)
        {
            int n;
            try { n = await stream.ReadAsync(buf.AsMemory(len, buf.Length - len)).ConfigureAwait(false); }
            catch { return null; }
            if (n <= 0) return len > 0 ? Encoding.ASCII.GetString(buf, 0, len) : null;
            len += n;
            if (len >= 4)
            {
                for (int i = 0; i <= len - 4; i++)
                {
                    if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                        return Encoding.ASCII.GetString(buf, 0, i);
                }
            }
        }
        return null;
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".svg" => "image/svg+xml",
        ".json" => "application/json; charset=utf-8",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };

    private static async Task SendHttpAsync(NetworkStream stream, int status, string type, string body)
        => await SendHttpAsync(stream, status, type, Encoding.UTF8.GetBytes(body)).ConfigureAwait(false);

    private static async Task SendHttpAsync(NetworkStream stream, int status, string type, byte[] body)
    {
        string reason = status switch { 200 => "OK", 400 => "Bad Request", 404 => "Not Found", _ => "Error" };
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
            await stream.WriteAsync(body).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch { }
    }

    private async Task ReadWsLoopAsync(RemoteClient client)
    {
        var stream = client.Stream;
        var hdr = new byte[2];
        var msg = new MemoryStream();
        while (client.Connected)
        {
            if (!await ReadExactAsync(stream, hdr, 2).ConfigureAwait(false)) break;
            bool fin = (hdr[0] & 0x80) != 0;
            int op = hdr[0] & 0x0F;
            bool masked = (hdr[1] & 0x80) != 0;
            long len = hdr[1] & 0x7F;
            if (len == 126)
            {
                var ext = new byte[2];
                if (!await ReadExactAsync(stream, ext, 2).ConfigureAwait(false)) break;
                len = (ext[0] << 8) | ext[1];
            }
            else if (len == 127)
            {
                var ext = new byte[8];
                if (!await ReadExactAsync(stream, ext, 8).ConfigureAwait(false)) break;
                len = 0;
                for (int i = 0; i < 8; i++) len = (len << 8) | ext[i];
            }
            if (len < 0 || len > 4 * 1024 * 1024) break;
            byte[] mask = new byte[4];
            if (masked && !await ReadExactAsync(stream, mask, 4).ConfigureAwait(false)) break;
            byte[] payload = new byte[len];
            if (len > 0 && !await ReadExactAsync(stream, payload, (int)len).ConfigureAwait(false)) break;
            if (masked) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

            if (op == 0x8) break;                       // close
            if (op == 0x9) { await client.SendRawAsync(0xA, payload).ConfigureAwait(false); continue; }  // ping -> pong
            if (op == 0xA) continue;                    // pong
            if (op == 0x1 || op == 0x2 || op == 0x0)
            {
                msg.Write(payload, 0, payload.Length);
                if (fin)
                {
                    string text = Encoding.UTF8.GetString(msg.GetBuffer(), 0, (int)msg.Length);
                    msg.SetLength(0);
                    try { OnText?.Invoke(client, text); } catch (Exception ex) { MainForm.Log("Remote OnText error: " + ex.Message); }
                }
            }
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buf, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n;
            try { n = await stream.ReadAsync(buf.AsMemory(got, count - got)).ConfigureAwait(false); }
            catch { return false; }
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }
}

internal sealed class RemoteClient : IDisposable
{
    public TcpClient Tcp { get; }
    public NetworkStream Stream { get; }
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _closed;

    public RemoteClient(TcpClient tcp, NetworkStream stream)
    {
        Tcp = tcp;
        Stream = stream;
    }

    public bool Connected => Volatile.Read(ref _closed) == 0 && Tcp.Connected;

    public void SendText(string text) => _ = SendRawAsync(0x1, Encoding.UTF8.GetBytes(text));

    public async Task SendRawAsync(int opcode, byte[] payload)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0) return;
            var frame = new MemoryStream();
            frame.WriteByte((byte)(0x80 | (opcode & 0x0F)));
            if (payload.Length <= 125) frame.WriteByte((byte)payload.Length);
            else if (payload.Length <= 65535)
            {
                frame.WriteByte(126);
                frame.WriteByte((byte)(payload.Length >> 8));
                frame.WriteByte((byte)(payload.Length & 0xFF));
            }
            else
            {
                frame.WriteByte(127);
                for (int i = 7; i >= 0; i--) frame.WriteByte((byte)((long)payload.Length >> (8 * i)));
            }
            frame.Write(payload, 0, payload.Length);
            await Stream.WriteAsync(frame.GetBuffer(), 0, (int)frame.Length).ConfigureAwait(false);
            await Stream.FlushAsync().ConfigureAwait(false);
        }
        catch { Close(); }
        finally { try { _sendLock.Release(); } catch { } }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { Tcp.Close(); } catch { }
    }

    public void Dispose() => Close();
}
