# LaserStudio

激光雕刻机控制软件。针对一台 diAO / Engraver 系列微型激光雕刻机的私有串口协议重写了上位机，目标是替代原厂难用的 Java Swing 软件。

当前状态：**可连接、可预览、可编辑图形、可下发雕刻任务（栅格模式）。首次真机雕刻仍建议低功率测试件验证。**

---

## 功能现状

### 已实现

- **连接**：串口 / 经典蓝牙 SPP；USB 921600 优先，失败自动回退 115200；蓝牙免 PIN（insecure RFCOMM）
- **运动**：回原点、绝对坐标移动、中心定位、区域轮廓预览、中止（基于真机校正过的 `0x0E` 四字节绝对坐标语义）
- **状态**：解析 28 字节设备状态帧，显示坐标、功率、深度、工作/预览/暂停状态
- **图形**：SVG / DXF 导入；多图层与部件组；勾选参与雕刻；宽高、比例锁、旋转、中心坐标、镜像、拖拽手柄
- **图片转轮廓**（手机主场景，PC 同样可用）：灰度 → 降噪 → Otsu 自动 / 自适应 / 手动阈值 → 连通域去噪 → 轮廓追踪 → 轻度 RDP + Chaikin 平滑 + 等距重采样 → 闭合曲线；三种提取模式（轮廓线 / 实色·黑区 / 实色·浅区）、实时预览、可调目标尺寸，一键加入图层
- **输入文本**：默认字体 **MiSans**，内置 9 档字重（ExtraLight / Light / Normal / Regular / Medium / Demibold / Semibold / Bold / Heavy）；从 `ui/fonts/*.ttf` 提取真矢量字形轮廓（自研轻量 TTF 解析，无第三方库），支持多行、字距、行距、左/中/右对齐、实色填充或轮廓描边、目标宽度缩放。缺字体文件时自动降级为系统字体高精度描摹（Windows 装有 MiSans 时效果一致）
- **图形处理**：对选中图层做几何加工——**仅保留边缘**（实色转轮廓描边）、**斜纹填充**（可调角度 0–180° 与间距，把实色区域换成平行线，出光更少更快）、**点状填充**（点阵化实色区域）、**路径简化**（RDP 容差减点）、**平滑**（Chaikin 曲线）；even-odd 规则正确处理孔洞；可一键还原到处理前
- **雕刻任务**：点「开始雕刻」→ 安全确认（勾选材料/护目镜/已预览）→ 下发任务（`0x64` 任务头 + `0x65` 分包按状态帧序号握手重发 + `0x10` 开始）→ 实时进度。**栅格雕刻**：勾选题材烘焙成 1bpp 位图逐行出光，适合实色填充与照片。桌面与 Android 两端都已接入
- **暂停 / 继续**：雕刻中或任务下发中可用，对应 `0x08 pause` / `0x09 goOn`；按钮文案与状态帧的暂停位（0x02）同步，桌面、Android、局域网远程三端一致
- **实色 / 轮廓区分**：SVG 的填充图形和图片工作台的「实色·黑区 / 实色·浅区」会标为实色件（画布半透明色块、图层列表 ◆ 实色、栅格化 evenodd 整块填充出光）；仅描边的图形标为轮廓件（○ 轮廓，只沿线出光）。孔洞会被挖空，确认弹窗列出两类数量
- **材质预设**：软木/木材、竹片、布料、皮革、不锈钢
- **主题**：暗紫（默认）、青色、浅色，localStorage 持久化
- **远程控制**：桌面端内置 HTTP/WebSocket 服务，局域网手机浏览器可共享同一会话与连接
- **Android**：独立 APK，WebView 承载同一份 UI，原生层负责蓝牙 SPP 与状态帧

### 已知限制

- **描边切割（矢量走刀）已移除**：曾实现过沿轮廓走刀的矢量模式（断笔哨兵 (30000,30000)/(50000,50000)，见 `docs/protocol_notes.md`），因实机效果不稳、真机断笔语义未完全验证，2026-12 按需求从界面移除，当前固定为栅格雕刻。任务头「空区功率/速度仍填实际值」的修复保留，对栅格任务同样重要
- **照片轮廓效果有限**：二值化路线适合白底扫描件、线条稿、卡通图；真实照片的渐变/阴影/反光会被阈值切碎。若需要照片场景，下一步应加边缘检测（Sobel/Canny）模式
- **风扇频率未涉及**：散热风扇由固件控制，改频率需要改固件，不在本项目范围
- **协议按单台真机逆向**：其他机型/固件版本可能需要调整参数，见 `docs/protocol_notes.md`
- **雕刻需真机验证**：任务帧做过字节级单测（Java 与 C# 参考逐字节一致）和 UI 无头浏览器验证，但出光全流程必须先用低功率测试件实机确认。出光有风险，请务必戴护目镜、保持通风、全程值守

---

## 目录结构

```
src/
  LaserStudio.Core/       协议、会话、串口传输、任务模型、虚拟设备（.NET 8 类库）
  LaserStudio.Desktop/    WinForms + WebView2 桌面壳，含局域网远程服务
  LaserStudio.Cli/        命令行调试/探针工具
tests/
  LaserStudio.Core.Tests/ Core 单元测试（21 项）
ui/
  index.html              共用 Web UI：桌面 WebView2 与 Android WebView 都加载这一份
  ttf.js                  轻量 TrueType 轮廓提取（文本功能用）
  fonts/                  MiSans 字体（不入库，见下方「字体」）
android/
  AndroidManifest.xml
  src/.../MainActivity.java   JS 桥、蓝牙 SPP、状态帧解析
  build.ps1               非 Gradle 构建脚本（aapt2 + javac + d8 + apksigner）
  signing.local.ps1.example 签名密码模板
  res/                    图标与资源
brand/
  icon.svg                图标矢量源文件（改图标改这里）
  LaserStudio.ico / icon512.png  派生尺寸
docs/
  protocol_notes.md       状态帧布局与命令帧要点
scripts/                  Python 调试脚本（串口探针、SVG 预览）
```

**重要**：`ui/index.html` 是唯一 UI 源。Android 的 `assets/ui/` 由 `build.ps1` 自动复制生成，不要直接改。

### 字体（MiSans）

文本功能默认使用 MiSans。字体文件较大（每档约 8MB），**不入库**。把下列文件放到 `ui/fonts/`：

```
MiSans-ExtraLight.ttf  MiSans-Light.ttf   MiSans-Normal.ttf
MiSans-Regular.ttf     MiSans-Medium.ttf  MiSans-Demibold.ttf
MiSans-Semibold.ttf    MiSans-Bold.ttf    MiSans-Heavy.ttf
```

Windows 上若已安装 MiSans，可直接运行 `scripts/fetch_misans.ps1` 从用户字体目录复制。桌面端 WebView2 与局域网远程（HTTP）会加载这些 ttf 做真矢量轮廓；Android APK 体积原因不打包字体，文本走系统字体描摹兜底。

---

## 构建

### 环境

- .NET 8 SDK
- Windows（桌面端为 WinForms）
- WebView2 Runtime
- Android 工具链（非 Gradle）：JDK 17、Android build-tools 14、Android 34 platform
  - 默认读取 `D:\AndroidDev`，可用环境变量 `ANDROID_TOOLCHAIN` 覆盖
  - 组件目录名需为 `jdk-17.0.21.1+2`、`android-14`、`android-34-ext12`

### 桌面端

```powershell
dotnet build src/LaserStudio.Desktop/LaserStudio.Desktop.csproj -c Release
dotnet test tests/LaserStudio.Core.Tests/LaserStudio.Core.Tests.csproj
```

输出在 `src/LaserStudio.Desktop/bin/Release/net8.0-windows/`。运行需要同目录的 `ui/`、`*.dll` 与 `LaserStudio.ico`。

### Android APK

首次构建前，复制模板并填入签名密码：

```powershell
Copy-Item android/signing.local.ps1.example android/signing.local.ps1
# 编辑 signing.local.ps1 填入自己的密码
```

也可以改用环境变量 `LASERSTUDIO_STOREPASS` / `LASERSTUDIO_KEYPASS`（优先级更高）。

然后：

```powershell
.\android\build.ps1
```

脚本会复制最新 `ui/index.html` 到 assets、编译、签名并验证，产物为 `android/LaserStudio.apk`。

> `laserstudio.keystore` 和 `signing.local.ps1` **不会**提交到 Git。换机器构建时会生成新的自签名证书，已安装旧版 APK 的手机需要先卸载再装。

---

## 发布到 Git 前的检查清单

1. **确认无敏感文件入库**：
   - `android/laserstudio.keystore`（签名密钥）
   - `android/signing.local.ps1`（本机密码）
   - `android/*.apk`、`android/*.apk.idsig`（构建产物）
   - 任何含个人照片的验证截图
   - 以上均已在 `.gitignore` 中排除，仍建议 `git status` 目视确认一遍
2. **逆向分析资料不要提交**：`diao_analysis/`（含原软件反编译的 class/jar 与设备蓝牙标识）不在本仓库内，也不建议加入
3. **许可证未定**：确定采用哪种开源协议后再添加 `LICENSE` 文件
4. **版本与变更记录**：发布首个版本时补 `CHANGELOG.md` 或 Git tag
5. **真机验证**：至少完成一次连接 → 导入 → 预览 → 回原点的完整流程后再对外发布

---

## 协议

命令帧、`0x0E` 绝对坐标、状态帧字段等逆向结论见 `docs/protocol_notes.md`。核心实现在 `src/LaserStudio.Core/Protocol/`。

> 本项目为个人逆向与重写作品，与设备原厂无关。使用激光设备请遵守当地法规并做好护目与通风。
