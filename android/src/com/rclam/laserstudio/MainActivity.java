package com.rclam.laserstudio;

import android.Manifest;
import android.app.Activity;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.bluetooth.BluetoothSocket;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.view.WindowManager;
import android.webkit.JavascriptInterface;
import android.webkit.ValueCallback;
import android.webkit.WebChromeClient;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;

import org.json.JSONArray;
import org.json.JSONObject;

import android.util.Base64;

import java.io.InputStream;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.UUID;

/**
 * LaserStudio 安卓壳：WebView 承载与桌面端同一套界面（assets/ui/index.html），
 * Java 侧直接通过经典蓝牙 SPP（insecure RFCOMM，免配对，与原 App 一致）连雕刻机，
 * 协议帧格式与 C# Core 完全一致（0xAB 主机帧 / 0xBA 28 字节状态帧）。
 */
public class MainActivity extends Activity {
    private static final UUID SPP_UUID = UUID.fromString("00001101-0000-1000-8000-00805F9B34FB");
    private static final int REQ_FILE = 1001;
    private static final int REQ_PERM = 1002;
    private static final int REQ_NOTIFY = 1003;
    private static final String CHANNEL_ID = "laserstudio_job";
    private static final int NOTIFY_ID = 1001;
    private static final byte[] EMPTY = new byte[0];

    private WebView web;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private ValueCallback<Uri[]> fileCallback;
    private volatile boolean notifyOn = true;   // 雕刻完成提醒开关（与 UI 同步）

    private final Object writeLock = new Object();
    private volatile BluetoothSocket btSocket;
    private volatile boolean running = false;
    private Thread readerThread, writerThread;
    private volatile String curName = "";
    private volatile int devW = 1600, devH = 1520;
    // 任务下发用：读者线程实时更新设备状态/包序号，任务线程据此握手重发
    private volatile int lastDevState = -1, lastDevSeq = -1;
    private volatile int lastDevFlags1 = 0;   // flags1：0x10 雕刻中 / 0x02 暂停（与 C# Flag1 一致）
    private volatile boolean jobRunning = false;
    private Thread jobThread;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        try { notifyOn = getSharedPreferences("laserstudio", MODE_PRIVATE).getBoolean("notify", true); } catch (Exception ignored) { }
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        try {
            getWindow().setStatusBarColor(Color.parseColor("#1d1b1e"));
            getWindow().setNavigationBarColor(Color.parseColor("#1d1b1e"));
        } catch (Exception ignored) { }

        web = new WebView(this);
        web.setBackgroundColor(Color.parseColor("#1d1b1e"));
        WebSettings ws = web.getSettings();
        ws.setJavaScriptEnabled(true);
        ws.setDomStorageEnabled(true);
        ws.setAllowFileAccess(true);
        ws.setAllowContentAccess(true);
        ws.setUseWideViewPort(true);
        ws.setLoadWithOverviewMode(false);
        ws.setTextZoom(100);
        try {
            ws.setAllowFileAccessFromFileURLs(true);
            ws.setAllowUniversalAccessFromFileURLs(true);
        } catch (Exception ignored) { }
        web.addJavascriptInterface(new Bridge(), "LaserAndroid");
        web.setWebViewClient(new WebViewClient());
        web.setWebChromeClient(new WebChromeClient() {
            @Override
            public boolean onShowFileChooser(WebView view, ValueCallback<Uri[]> callback, FileChooserParams params) {
                if (fileCallback != null) {
                    try { fileCallback.onReceiveValue(null); } catch (Exception ignored) { }
                }
                fileCallback = callback;
                try {
                    Intent i = new Intent(Intent.ACTION_GET_CONTENT);
                    i.addCategory(Intent.CATEGORY_OPENABLE);
                    i.setType("*/*");
                    startActivityForResult(Intent.createChooser(i, "选择 SVG / DXF 文件"), REQ_FILE);
                    return true;
                } catch (Exception e) {
                    fileCallback = null;
                    return false;
                }
            }
        });
        setContentView(web);
        requestBtPermissionIfNeeded();
        web.loadUrl("file:///android_asset/ui/index.html");
    }

    private void requestBtPermissionIfNeeded() {
        if (Build.VERSION.SDK_INT >= 31
                && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED) {
            try { requestPermissions(new String[]{ Manifest.permission.BLUETOOTH_CONNECT }, REQ_PERM); } catch (Exception ignored) { }
        }
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == REQ_PERM) sendHello();
        if (requestCode == REQ_NOTIFY) { /* 通知权限结果：发送时再检查即可 */ }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        if (requestCode == REQ_FILE) {
            Uri[] out = null;
            if (resultCode == RESULT_OK && data != null && data.getData() != null) out = new Uri[]{ data.getData() };
            if (fileCallback != null) {
                try { fileCallback.onReceiveValue(out); } catch (Exception ignored) { }
                fileCallback = null;
            }
            return;
        }
        super.onActivityResult(requestCode, resultCode, data);
    }

    @Override
    protected void onDestroy() {
        disconnectDevice(false);
        super.onDestroy();
    }

    // ════════════════ JS 桥 ════════════════
    private class Bridge {
        @JavascriptInterface
        public void postMessage(String json) {
            try { handleCommand(json); }
            catch (Exception e) { sendError("指令失败：" + e.getMessage()); }
        }

        @JavascriptInterface
        public String platform() { return "android"; }
    }

    private void handleCommand(String json) {
        try {
            JSONObject o = new JSONObject(json);
            String cmd = o.optString("cmd");
            if ("hello".equals(cmd)) {
                sendHello();
            } else if ("connect".equals(cmd)) {
                connectDevice(o.optString("port"));
            } else if ("disconnect".equals(cmd)) {
                disconnectDevice(true);
            } else if ("frame".equals(cmd)) {
                int cx = o.optInt("cx"), cy = o.optInt("cy"), w = o.optInt("w"), h = o.optInt("h");
                sendFrame(0x04, new byte[]{
                        (byte) (cx >> 8), (byte) cx, (byte) (cy >> 8), (byte) cy,
                        (byte) (w >> 8), (byte) w, (byte) (h >> 8), (byte) h });
            } else if ("stopFrame".equals(cmd)) {
                sendFrame(0x06, EMPTY);
            } else if ("home".equals(cmd)) {
                sendFrame(0x0F, EMPTY);
            } else if ("jogTo".equals(cmd)) {
                int x = Math.max(0, Math.min(devW - 1, o.optInt("x")));
                int y = Math.max(0, Math.min(devH - 1, o.optInt("y")));
                sendFrame(0x0E, new byte[]{ (byte) (x >> 8), (byte) x, (byte) (y >> 8), (byte) y });
            } else if ("estop".equals(cmd)) {
                sendFrame(0x06, EMPTY);
                sendFrame(0x07, EMPTY);
                jobRunning = false;
            } else if ("pause".equals(cmd)) {
                sendFrame(0x08, EMPTY);
            } else if ("resume".equals(cmd)) {
                sendFrame(0x09, EMPTY);
            } else if ("startJob".equals(cmd)) {
                startJob(o);
            } else if ("repeat".equals(cmd)) {
                // 重复上次雕刻：设备 Flash 已有任务，只发 0x10 启动（等同设备面板的开始键）
                try {
                    sendFrame(0x10, EMPTY);
                    JSONObject done = new JSONObject();
                    done.put("type", "jobDone"); sendMsg(done);   // 结束 UI 的"任务下发中"
                } catch (Exception ignored) { }
            } else if ("setNotify".equals(cmd)) {
                notifyOn = o.optBoolean("on", true);
                try { getSharedPreferences("laserstudio", MODE_PRIVATE).edit().putBoolean("notify", notifyOn).apply(); } catch (Exception ignored) { }
                if (notifyOn) requestNotifyPermission();
            } else if ("notifyDone".equals(cmd)) {
                notifyDone(o.optString("title", "雕刻完成"), o.optString("text", "任务已结束"));
            } else if ("copy".equals(cmd)) {
                final String text = o.optString("text");
                ui.post(new Runnable() {
                    @Override public void run() {
                        try {
                            ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                            if (cm != null) cm.setPrimaryClip(ClipData.newPlainText("LaserStudio", text));
                        } catch (Exception ignored) { }
                    }
                });
            }
        } catch (Exception e) {
            sendError("指令解析失败：" + e.getMessage());
        }
    }

    // ════════════════ 设备列表 / 连接 ════════════════
    private void sendHello() {
        try {
            JSONArray ports = new JSONArray();
            String def = "";
            List<BluetoothDevice> devs = bondedDevices();
            for (BluetoothDevice d : devs) {
                String mac = "";
                String name = "";
                try { mac = d.getAddress(); } catch (Exception ignored) { }
                try { name = d.getName(); } catch (Exception ignored) { }
                if (name == null || name.isEmpty()) name = mac;
                JSONObject p = new JSONObject();
                p.put("id", mac);
                p.put("name", name);
                ports.put(p);
                if (def.isEmpty() && name.toLowerCase(Locale.ROOT).contains("engraver")) def = mac;
            }
            if (def.isEmpty() && !devs.isEmpty()) {
                try { def = devs.get(0).getAddress(); } catch (Exception ignored) { }
            }
            JSONObject m = new JSONObject();
            m.put("type", "hello");
            m.put("ports", ports);
            m.put("defaultPort", def);
            m.put("shared", false);
            m.put("remote", new JSONArray());
            sendMsg(m);
        } catch (Exception e) {
            sendError("读取蓝牙设备失败：" + e.getMessage());
        }
    }

    private List<BluetoothDevice> bondedDevices() {
        List<BluetoothDevice> out = new ArrayList<>();
        try {
            BluetoothAdapter a = BluetoothAdapter.getDefaultAdapter();
            if (a == null || !a.isEnabled()) return out;
            if (Build.VERSION.SDK_INT >= 31
                    && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED) return out;
            Set<BluetoothDevice> set = a.getBondedDevices();
            if (set != null) out.addAll(set);
        } catch (Exception ignored) { }
        return out;
    }

    private void connectDevice(final String mac) {
        disconnectDevice(false);
        if (mac == null || mac.isEmpty()) { sendError("请选择蓝牙设备"); return; }
        final BluetoothAdapter a = BluetoothAdapter.getDefaultAdapter();
        if (a == null) { sendError("此设备不支持蓝牙"); return; }
        if (Build.VERSION.SDK_INT >= 31
                && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED) {
            ui.post(new Runnable() {
                @Override public void run() { requestBtPermissionIfNeeded(); }
            });
            sendError("需要蓝牙权限，请授权后再点连接");
            return;
        }
        if (!a.isEnabled()) { sendError("请先打开手机蓝牙"); return; }
        sendSimple("connecting", "正在连接蓝牙设备…");
        new Thread(new Runnable() {
            @Override public void run() {
            BluetoothSocket sock = null;
            try {
                BluetoothDevice dev = a.getRemoteDevice(mac);
                String nm = mac;
                try {
                    String n = dev.getName();
                    if (n != null && !n.isEmpty()) nm = n;
                } catch (Exception ignored) { }
                try { a.cancelDiscovery(); } catch (Exception ignored) { }
                try {
                    // 免配对 RFCOMM（与原 App 一致，不需要手动输入 PIN）
                    sock = dev.createInsecureRfcommSocketToServiceRecord(SPP_UUID);
                    sock.connect();
                } catch (Exception e1) {
                    try { if (sock != null) sock.close(); } catch (Exception ignored) { }
                    sock = dev.createRfcommSocketToServiceRecord(SPP_UUID);
                    sock.connect();
                }
                btSocket = sock;
                curName = nm;
                running = true;
                sendSimple("connecting", "已建立蓝牙连接，等待设备状态帧…");
                startPipes(sock);
            } catch (Exception e) {
                try { if (sock != null) sock.close(); } catch (Exception ignored) { }
                btSocket = null;
                running = false;
                sendError("连接失败：" + (e.getMessage() == null ? e.getClass().getSimpleName() : e.getMessage()));
            }
            }
        }, "bt-connect").start();
    }

    private void disconnectDevice(boolean notify) {
        running = false;
        BluetoothSocket s = btSocket;
        btSocket = null;
        try { if (s != null) s.close(); } catch (Exception ignored) { }
        if (notify) sendSimple("disconnected", null);
    }

    // ════════════════ 收发线程 ════════════════
    private void startPipes(final BluetoothSocket sock) {
        writerThread = new Thread(new Runnable() {
            @Override public void run() {
            try {
                OutputStream os = sock.getOutputStream();
                while (running && sock.isConnected()) {
                    synchronized (writeLock) {
                        os.write(buildFrame(0x01, EMPTY));
                        os.flush();
                    }
                    Thread.sleep(120);
                }
            } catch (Exception ignored) { }
            }
        }, "bt-poll");
        writerThread.start();

        readerThread = new Thread(new Runnable() {
            @Override public void run() {
            final byte[] buf = new byte[1024];
            int len = 0;
            boolean announced = false;
            try {
                InputStream is = sock.getInputStream();
                while (running && sock.isConnected()) {
                    if (len >= buf.length - 64) {
                        System.arraycopy(buf, len - 64, buf, 0, 64);
                        len = 64;
                    }
                    int n = is.read(buf, len, buf.length - len);
                    if (n <= 0) break;
                    len += n;
                    int pos = 0;
                    while (pos + 28 <= len) {
                        if ((buf[pos] & 0xFF) != 0xBA) { pos++; continue; }
                        int sum = 0;
                        for (int i = 0; i < 26; i++) sum += (buf[pos + i] & 0xFF);
                        int chk = ((buf[pos + 26] & 0xFF) << 8) | (buf[pos + 27] & 0xFF);
                        if ((sum & 0xFFFF) != chk) { pos++; continue; }
                        int[] sf = parseStatus(buf, pos);
                        lastDevSeq = sf[10];
                        lastDevFlags1 = sf[11];
                        lastDevState = sf[12] & 7;
                        if (!announced) {
                            announced = true;
                            sendConnected(sf);
                        }
                        sendStatus(sf);
                        pos += 28;
                    }
                    if (pos > 0) {
                        System.arraycopy(buf, pos, buf, 0, len - pos);
                        len -= pos;
                    }
                }
            } catch (Exception ignored) { }
            if (running) {
                running = false;
                try { sock.close(); } catch (Exception ignored) { }
                if (btSocket == sock) btSocket = null;
                sendSimple("disconnected", null);
            }
            }
        }, "bt-read");
        readerThread.start();
    }

    private void sendFrame(int cmd, byte[] payload) {
        BluetoothSocket s = btSocket;
        if (s == null || !running) return;
        try {
            synchronized (writeLock) {
                OutputStream os = s.getOutputStream();
                os.write(buildFrame(cmd, payload));
                os.flush();
            }
        } catch (Exception e) {
            sendError("发送失败：" + e.getMessage());
        }
    }

    // ════════════════ 雕刻任务下发（栅格模式，与 C# Core 状态机一致） ════════════════
    private void sendJobProgress(String phase, int pct, int packet, int total) {
        try {
            JSONObject m = new JSONObject();
            m.put("type", "jobProgress"); m.put("phase", phase);
            m.put("percent", pct); m.put("packet", packet); m.put("total", total);
            sendMsg(m);
        } catch (Exception ignored) { }
    }

    /** 中止当前任务：停掉下发循环、发 0x06+0x07 终止设备端雕刻/暂停的任务，等设备回空闲。 */
    private void abortCurrentJob() {
        jobRunning = false;
        Thread t = jobThread;
        if (t != null) {
            try { t.join(3000); } catch (InterruptedException ignored) { }
            jobThread = null;
        }
        sendFrame(0x06, EMPTY);   // 停止区域定位/预览
        sendFrame(0x07, EMPTY);   // 停止雕刻（含暂停中的任务）
        long t0 = System.currentTimeMillis();
        while (System.currentTimeMillis() - t0 < 3000) {
            int st = lastDevState, f1 = lastDevFlags1;
            // 空闲判据与 C# 一致：非忙(state!=1) 且 非雕刻(0x10) 且 非暂停(0x02)
            if (st >= 0 && st != 1 && (f1 & 0x12) == 0) break;
            sleep(20);
        }
    }

    private void startJob(final JSONObject o) {
        if (btSocket == null || !running) { sendError("设备未连接"); return; }
        try {
            final int w = o.getInt("w"), h = o.getInt("h");
            final int cx = o.getInt("cx"), cy = o.getInt("cy");
            final int power = o.getInt("power"), speed = o.getInt("speed"), repeat = o.getInt("repeat");
            final boolean vector = o.has("points");
            final byte[] buf;
            final int pointCount;
            if (vector) {
                // 描边切割（矢量模式）：扁平点流 [x0,y0,x1,y1,...]，含 30000/50000 断笔哨兵
                JSONArray ja = o.getJSONArray("points");
                int n = ja.length();
                if (n < 4 || n % 2 != 0) throw new IllegalArgumentException("矢量点流长度非法");
                buf = new byte[n * 2];
                int j = 0;
                for (int i = 0; i < n; i += 2) {
                    int x = ja.getInt(i), y = ja.getInt(i + 1);
                    buf[j++] = (byte) (x >> 8); buf[j++] = (byte) x;
                    buf[j++] = (byte) (y >> 8); buf[j++] = (byte) y;
                }
                pointCount = n / 2;
            } else {
                final byte[] raster = Base64.decode(o.getString("raster"), Base64.DEFAULT);
                final int bpr = (w + 7) / 8;
                if (w <= 0 || h <= 0 || w > 4096 || h > 4096) throw new IllegalArgumentException("栅格尺寸非法");
                if (raster.length < bpr * h) throw new IllegalArgumentException("栅格数据不足");
                buf = raster;
                pointCount = 0;
            }

            // 开始新任务先中止旧任务（含暂停中的），否则会卡在“设备忙”且旧任务还挂在设备上
            abortCurrentJob();

            jobRunning = true;
            jobThread = new Thread(new Runnable() {
                @Override public void run() { runJob(vector, pointCount, w, h, cx, cy, power, speed, repeat, buf); }
            }, "bt-job");
            jobThread.start();
        } catch (Exception e) {
            jobRunning = false;
            sendError("任务解析失败：" + e.getMessage());
        }
    }

    private void runJob(boolean vector, int pointCount, int w, int h, int cx, int cy, int power, int speed, int repeat, byte[] data) {
        try {
            int dataBytes = data.length;
            int total = dataBytes == 0 ? 0 : (dataBytes + 3999) / 4000;
            int sectors = (34 + dataBytes) / 4094 + 1;
            // 0x64 任务头：34 字节负载；栅格任务=栅格区填充，矢量任务=矢量区填充
            byte[] head = vector
                    ? buildJobHeaderVector(sectors, cx, cy, w, h, power, speed, repeat, pointCount)
                    : buildJobHeader(sectors, cx, cy, w, h, power, speed, repeat, 34 + dataBytes);
            sendJobProgress("erasing", 0, 0, total);

            // 1) 等设备空闲（未在雕刻/暂停，判据与 C# 一致）
            long t0 = System.currentTimeMillis();
            while (jobRunning && (lastDevState < 0 || lastDevState == 1 || (lastDevFlags1 & 0x12) != 0)) {
                if (System.currentTimeMillis() - t0 > 6000) throw new IllegalStateException("设备忙，未进入空闲");
                sleep(10);
            }
            // 2) 发任务头，等 state==2 && seq==0，每 250ms 重发
            long lastHead = 0; t0 = System.currentTimeMillis();
            while (jobRunning) {
                if (lastDevState == 2 && lastDevSeq == 0) break;
                if (lastDevState != 1 && System.currentTimeMillis() - lastHead >= 250) {
                    sendFrame(0x64, head); lastHead = System.currentTimeMillis();
                }
                if (System.currentTimeMillis() - t0 > 15000) throw new IllegalStateException("设备未响应任务头");
                sleep(5);
            }
            if (!jobRunning) return;

            // 3) 逐包下发，设备以包序号确认/请求重发
            sendJobProgress("sending", 0, 0, total);
            int lastSent = -1;
            long sentAt = System.currentTimeMillis();
            t0 = System.currentTimeMillis();
            long maxMs = Math.max(15000, (long) total * 400 + 10000);
            sendDataPacket(data, 0); lastSent = 0; sentAt = System.currentTimeMillis();
            while (jobRunning) {
                if (lastDevSeq >= total) break;              // 设备收齐
                if (lastDevState == 2) {
                    int want = lastDevSeq;
                    if (want >= 0 && want < total && want != lastSent) {
                        sendDataPacket(data, want); lastSent = want; sentAt = System.currentTimeMillis();
                    } else if (System.currentTimeMillis() - sentAt > 400) {
                        sendDataPacket(data, lastSent < 0 ? 0 : lastSent);
                        sentAt = System.currentTimeMillis();
                    }
                    if (lastSent >= 0) {
                        int pct = (int) ((long) lastSent * 4000 * 100 / Math.max(1, dataBytes));
                        sendJobProgress("sending", Math.min(99, pct), lastSent, total);
                    }
                }
                if (System.currentTimeMillis() - t0 > maxMs) throw new IllegalStateException("数据下发超时");
                sleep(2);
            }
            if (!jobRunning) return;

            // 4) 发开始雕刻
            sendFrame(0x10, EMPTY);
            try {
                JSONObject done = new JSONObject();
                done.put("type", "jobDone"); sendMsg(done);
            } catch (Exception ignored) { }
        } catch (Exception e) {
            sendError("雕刻任务失败：" + (e.getMessage() == null ? e.getClass().getSimpleName() : e.getMessage()));
        } finally {
            jobRunning = false;
        }
    }

    private void sendDataPacket(byte[] data, int seq) {
        int off = seq * 4000;
        if (off >= data.length) return;
        int len = Math.min(4000, data.length - off);
        byte[] chunk = Arrays.copyOfRange(data, off, off + len);
        // 0x65 负载 = seq(2) + data；整帧长 = data+8
        byte[] payload = new byte[2 + len];
        payload[0] = (byte) (seq >> 8); payload[1] = (byte) seq;
        System.arraycopy(chunk, 0, payload, 2, len);
        sendFrame(0x65, payload);
    }

    /** 0x64 的 34 字节负载，字段偏移与 C# CommandFrame.BuildJobHeader 完全一致。 */
    private static byte[] buildJobHeader(int sectors, int cx, int cy, int w, int h,
                                         int power, int speed, int repeat, int vectorOffset) {
        byte[] p = new byte[34];
        put16(p, 0, sectors); p[2] = 1;
        put16(p, 3, cx); put16(p, 5, cy); put16(p, 7, w); put16(p, 9, h);
        put16(p, 11, 34);            // 栅格偏移固定 34
        p[13] = (byte) power; p[14] = (byte) speed;
        // 原软件约定：两侧功率/速度/中心永远填实际值，空区只把宽高置 0
        put16(p, 15, cx); put16(p, 17, cy); // 矢量中心 = 图形中心
        put32(p, 23, vectorOffset & 0xFFFFFFFFL);
        p[27] = (byte) power; p[28] = (byte) speed;
        put32(p, 29, 0);             // 矢量点数
        p[33] = (byte) repeat;
        return p;
    }

    /** 0x64 纯矢量任务头：栅格宽高 0，但中心/功率/速度必须与矢量区一致填实际值
     *  （原软件 Android PackCutUtil type=2 的 flashRead 正是这么写的；填 0 会导致真机回原点后不动）。 */
    private static byte[] buildJobHeaderVector(int sectors, int cx, int cy, int w, int h,
                                               int power, int speed, int repeat, int pointCount) {
        byte[] p = new byte[34];
        put16(p, 0, sectors); p[2] = 1;
        // 栅格区：宽高 = 0（无位图），但中心/功率/速度与矢量区一致
        put16(p, 3, cx); put16(p, 5, cy);
        put16(p, 11, 34);
        p[13] = (byte) power; p[14] = (byte) speed;
        // 矢量区：中心/宽高 = 点流外接框，偏移 34（无栅格数据），功率/速度/点数
        put16(p, 15, cx); put16(p, 17, cy); put16(p, 19, w); put16(p, 21, h);
        put32(p, 23, 34);
        p[27] = (byte) power; p[28] = (byte) speed;
        put32(p, 29, pointCount & 0xFFFFFFFFL);
        p[33] = (byte) repeat;
        return p;
    }

    private static void put16(byte[] a, int i, int v) { a[i] = (byte) (v >> 8); a[i + 1] = (byte) v; }
    private static void put32(byte[] a, int i, long v) {
        a[i] = (byte) (v >> 24); a[i + 1] = (byte) (v >> 16);
        a[i + 2] = (byte) (v >> 8); a[i + 3] = (byte) v;
    }
    private static void sleep(long ms) { try { Thread.sleep(ms); } catch (InterruptedException ignored) { } }

    /** 主机帧：[0xAB, cmd, lenH, lenL, payload..., sumH, sumL]，len = 6 + payload 长度，校验为前 len-2 字节累加和（大端）。 */
    private static byte[] buildFrame(int cmd, byte[] payload) {
        int len = 6 + payload.length;
        byte[] f = new byte[len];
        f[0] = (byte) 0xAB;
        f[1] = (byte) cmd;
        f[2] = (byte) ((len >> 8) & 0xFF);
        f[3] = (byte) (len & 0xFF);
        System.arraycopy(payload, 0, f, 4, payload.length);
        int sum = 0;
        for (int i = 0; i < len - 2; i++) sum += f[i] & 0xFF;
        f[len - 2] = (byte) ((sum >> 8) & 0xFF);
        f[len - 1] = (byte) (sum & 0xFF);
        return f;
    }

    /** 28 字节状态帧；字段偏移与 C# StatusFrame 一致。返回 [hw, fw, w_mm, h_mm, x, y, progress, depth, power, speed, seq, flags1, flags2, machine, res, devtype]。 */
    private int[] parseStatus(byte[] b, int p) {
        int hw = b[p + 4] & 0xFF;
        int fw = ((b[p + 5] & 0xFF) << 8) | (b[p + 6] & 0xFF);
        int w = ((b[p + 7] & 0xFF) << 8) | (b[p + 8] & 0xFF);
        int h = ((b[p + 9] & 0xFF) << 8) | (b[p + 10] & 0xFF);
        int x = ((b[p + 11] & 0xFF) << 8) | (b[p + 12] & 0xFF);
        int y = ((b[p + 13] & 0xFF) << 8) | (b[p + 14] & 0xFF);
        int progress = b[p + 15] & 0xFF;
        int depth = b[p + 16] & 0xFF;
        int power = b[p + 17] & 0xFF;
        int speed = b[p + 18] & 0xFF;
        int seq = ((b[p + 19] & 0xFF) << 8) | (b[p + 20] & 0xFF);
        int flags1 = b[p + 21] & 0xFF;
        int flags2 = b[p + 22] & 0xFF;
        int machine = b[p + 23] & 0xFF;
        int res = b[p + 24] & 0xFF;
        int devtype = b[p + 25] & 0xFF;
        return new int[]{ hw, fw, w, h, x, y, progress, depth, power, speed, seq, flags1, flags2, machine, res, devtype };
    }

    private void sendConnected(int[] sf) {
        double mmPerPx = sf[14] > 0 ? 1.0 / sf[14] : 0.05;
        try {
            devW = (int) Math.round(sf[2] / mmPerPx);
            devH = (int) Math.round(sf[3] / mmPerPx);
            JSONObject dev = new JSONObject();
            dev.put("w", sf[2]);
            dev.put("h", sf[3]);
            dev.put("mmPerPx", mmPerPx);
            dev.put("fw", sf[1]);
            dev.put("hw", sf[0]);
            dev.put("machine", sf[13]);
            dev.put("devtype", sf[15]);
            JSONObject m = new JSONObject();
            m.put("type", "connected");
            m.put("port", curName);
            m.put("baud", 0);
            m.put("device", dev);
            sendMsg(m);
        } catch (Exception ignored) { }
    }

    private void sendStatus(int[] sf) {
        double mmPerPx = sf[14] > 0 ? 1.0 / sf[14] : 0.05;
        try {
            JSONObject st = new JSONObject();
            st.put("x", sf[4]);
            st.put("y", sf[5]);
            st.put("flags1", sf[11]);
            st.put("flags2", sf[12]);
            st.put("progress", sf[6]);
            st.put("power", sf[8]);
            st.put("speed", sf[9]);
            st.put("seq", sf[10]);
            st.put("w_mm", sf[2]);
            st.put("h_mm", sf[3]);
            st.put("mmPerPx", mmPerPx);
            st.put("machine", sf[13]);
            st.put("devtype", sf[15]);
            st.put("fw", sf[1]);
            st.put("hw", sf[0]);
            JSONObject m = new JSONObject();
            m.put("type", "status");
            m.put("st", st);
            sendMsg(m);
        } catch (Exception ignored) { }
    }

    private void sendMsg(final JSONObject m) {
        final String txt = m.toString();
        ui.post(new Runnable() {
            @Override public void run() {
                try {
                    WebView w = web;
                    if (w != null) {
                        w.evaluateJavascript("window.__androidOnMessage && window.__androidOnMessage(" + JSONObject.quote(txt) + ");", null);
                    }
                } catch (Exception ignored) { }
            }
        });
    }

    private void sendSimple(String type, String message) {
        try {
            JSONObject m = new JSONObject();
            m.put("type", type);
            if (message != null) m.put("message", message);
            sendMsg(m);
        } catch (Exception ignored) { }
    }

    private void sendError(String message) {
        sendSimple("error", message);
    }

    // ════════════════ 雕刻完成系统通知（参考 nova-uploader） ════════════════
    private void requestNotifyPermission() {
        if (Build.VERSION.SDK_INT >= 33) {
            try {
                if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
                    requestPermissions(new String[]{ Manifest.permission.POST_NOTIFICATIONS }, REQ_NOTIFY);
            } catch (Exception ignored) { }
        }
    }
    private void ensureChannel() {
        if (Build.VERSION.SDK_INT < 26) return;
        try {
            NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm != null && nm.getNotificationChannel(CHANNEL_ID) == null) {
                NotificationChannel ch = new NotificationChannel(CHANNEL_ID, "雕刻任务", NotificationManager.IMPORTANCE_DEFAULT);
                ch.setDescription("雕刻完成提醒");
                nm.createNotificationChannel(ch);
            }
        } catch (Exception ignored) { }
    }
    private void notifyDone(String title, String text) {
        if (!notifyOn) return;
        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) return;
        try {
            ensureChannel();
            int pflags = Build.VERSION.SDK_INT >= 23 ? PendingIntent.FLAG_IMMUTABLE : 0;
            PendingIntent pi = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), pflags);
            Notification.Builder b = Build.VERSION.SDK_INT >= 26
                    ? new Notification.Builder(this, CHANNEL_ID) : new Notification.Builder(this);
            b.setSmallIcon(android.R.drawable.stat_sys_download_done)
                    .setContentTitle(title)
                    .setContentText(text)
                    .setAutoCancel(true)
                    .setContentIntent(pi);
            NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm != null) nm.notify(NOTIFY_ID, b.build());
        } catch (Exception ignored) { }
    }
}
