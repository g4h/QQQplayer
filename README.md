# QQQplayer

> **Modern Local & Jellyfin Media Player for Windows 10/11**  
> **QQQplayer** 是一款基于 `.NET 8 + WinUI 3 + libmpv` 的 Windows 现代本地与 Jellyfin 媒体播放器 —— 集现代化媒体库、零拷贝 GPU AI 补帧与 RTX 超分、本地大模型实时字幕翻译、Whisper 离线语音听译、交互式点词查词以及内置 Flash (`.swf`) 课件播放于一体。

---

## 界面预览

**媒体库概览、多库 / Jellyfin 融合与海报墙「接着看」（暖杏奶咖皮肤）**

![QQQplayer 媒体库概览](docs/screenshots/home.jpg)

**播放界面、悬浮控制条与本地 AI 实时双语字幕翻译**

![QQQplayer 实时双语 AI 字幕翻译](docs/screenshots/player-ai-subtitle.jpg)

---

## 更新日志

### v3.2.0（2026-12-08）
- **冷启动与首屏大幅提速**
  - 新增配置内存缓存（`SettingsStore`）与 GPU 适配器信息进程级缓存（`GpuInfo`），消除启动期重复读盘与注册表遍历。
  - 新增数据库初始化快速通道（`DbInitializer` `user_version=2`），常规启动跳过 EF Core 迁移检查，并与 `libmpv` 初始化并行执行。
  - 非首屏重型服务（词典、Flash 引擎、ASR、字幕翻译、RIFE 管理器等）改为按需懒加载；首屏与左侧导航栏优先渲染本地媒体库，Jellyfin 视图后台异步增量合并（带 15 秒缓存）。
- **打开与切换视频首帧提速**
  - 本地直接拖入/打开未入库文件时跳过二次 `libmpv` 预探测，开播就绪后再异步回填元信息；目录播放队列改为后台构建，并以 `PathKey` 唯一索引分片查询替代全表扫描。
  - Jellyfin 点播并行解析播放地址与续播进度，兄弟剧集队列与播放上报异步不阻塞开播。
  - 断点续播改用 `libmpv` 原生 `start=` 参数直接从目标时间点起播，配合异步 `loadfile` 消除二次 Seek 卡顿。
- **缩略图与运行期优化**
  - 抽帧器改为 `480px` 缩放 + `JPEG` 压缩 + 关键帧快速定位，大幅缩小缓存体积并提升抽帧与滚动加载速度（兼容清理历史 `.png` 缓存）。
  - 音/字幕轨列表改为单次 JSON 解析；交互式字幕浮层窗口按需延迟创建；播放进度通知前置 200ms 节流；卡片标签预计算与首页画刷缓存减少滚动 GC。

### v3.1.1（2026-12-08）
- **稳定性、并发与安全加固**
  - 修复 `libmpv` 日志回调结构体 ABI 对齐、观察属性注册时序、句柄引用计数保护与暂停状态下 Seek 意外自动恢复播放的问题；缩略图抽帧池改为无锁空闲槽队列。
  - SQLite 切换为 `Cache=Private`，通过连接拦截器统一生效 `PRAGMA busy_timeout=5000` 与 `synchronous=NORMAL`，并优化退出释放顺序。
  - 加固 Whisper ASR / RIFE ONNX 模型下载超时控制、内容类型与校验和验证；完善主窗口、媒体库页面、悬停查词浮层及 Jellyfin 客户端的异常与并发防护。
  - 优化「一键最强画质」预设为 `RTX VSR 超分 + RIFE AI 插帧`。

---

## 核心特色功能

### 1. 原生 WinUI 3 高颜值界面与多套主题皮肤
- **WinUI 3 + Mica 通透质感**：基于 Windows App SDK 2.4 构建，支持侧边栏导航、无边框悬浮播放器控制条与顶栏（播放中自动隐藏，鼠标移动或暂停即现）。
- **4 套内置主题皮肤实时切换**：提供 **冰川雪白**、**暖杏奶咖**、**晴空蔚蓝**、**蔚蓝深海** 四套主题，覆盖浅色与深色高饱和视觉风格。
- **Windows 10 & Windows 11 双系统自适应**：内置 `SymbolThemeFontFamily` 与 `Segoe Fluent Icons / Segoe MDL2 Assets` 自动适配，在 Windows 10 (1809+) 与 Windows 11 上图标均可正常显示。

### 2. 类 Plex / OPlayer 本地媒体库与智能进度管理
- **多媒体库分类管理**：可自由新建多个独立媒体库、控制是否在首页展示、自定义文件夹递归扫描与 `FileSystemWatcher` 实时增删同步。
- **虚拟化海报墙 & 列表双视图**：目录内数千部影片流畅滚动不卡顿；卡片自动展示抽帧缩略图、分辨率/时长信息与底部播放进度角标。
- **后台抽帧智能避让**：利用 `libmpv` 自动为未生成封面的视频抽帧缓存，**开始播放时自动暂停后台抽帧与重任务**，避免抢占解码与 CPU 资源；对于拔掉的外接硬盘或离线目录自动跳过且不误删索引。
- **自然排序、标题清洗与文件管理**：自动清洗文件名中的年份/分辨率/压制组标签，按自然数字顺序（`1, 2, ..., 10`）整理剧集并支持上下集连播；内置收藏夹、目录隐藏、跨媒体库无损迁移（保留播放进度与封面）。
- **SQLite 断点续播**：播放进度定时持久化到本机 `%LOCALAPPDATA%\Qplayer\`，打开影片自动续播并汇总至首页「继续观看」。

### 3. 全格式硬解播放 + 内置 Flash (`.swf`) 课件引擎
- **全能播放内核**：基于内置 FFmpeg 的 `libmpv` 引擎，支持 `.mp4`、`.mkv`、`.avi`、`.ts`、`.flv`、`.m4v`、`.mov`、`.wmv`、`.webm`、`.mpg`/`.mpeg`、`.m2ts`/`.mts`、`.3gp`、`.ogv`、`.vob`、`.rmvb`/`.rm`、`.asf`、`.iso`、`.bdmv` 等主流容器，支持内嵌/外挂字幕与多音轨快速切换。
- **解码模式灵活切换**：支持 **Auto / NVDEC / D3D11VA / 纯软解** 回退，兼顾性能与极端老旧片源兼容性。
- **独立 Flash (`.swf`) 课件播放引擎**：针对老旧教学课件与 `.swf` 动画，内置 **WebView2 + Ruffle WASM** 懒加载引擎（仅打开 `.swf` 时启动，日常播视频零内存开销），支持进度拖拽、倍速、音量、全屏与续播记录。

### 4. 零拷贝 GPU AI 补帧与 NVIDIA RTX 画质增强
- **开箱即用，免装 Python / VapourSynth**：彻底摆脱传统桌面补帧工具复杂的环境变量、Python 与 VapourSynth 插件配置，纯原生 Direct3D 11/12 + WGC + DirectML 零拷贝管线直出到桌面宿主窗口。
- **双模式 GPU 实时插帧**：
  - **HLSL 光流插帧**：轻量级 Direct3D 计算着色器光流补帧，低显存占用、极低延迟，任意 DX12 显卡可用。
  - **DirectML RIFE AI 真插帧**：内置对 `rife_v4.26`、`rife_v4.25_lite`、`rife_v4.6` ONNX 模型的按需自动下载与 SHA-256 校验，结合 GPU 场景切换检测（Scene Cut Detection）防止切镜鬼影。
- **NVIDIA RTX 超分（VSR）与 HDR 并发协作**：通过 `libmpv` `d3d11vpp` 滤镜硬件触发 NVIDIA RTX Video Super Resolution 超分与 HDR 增强，且**支持与 GPU AI 补帧同时开启**。

### 5. 全链路本地 AI 字幕工作台（翻译 · 听译 · 点词查词）
> 所有 AI 模型**默认不随安装包捆绑**，仅在用户主动启用并弹窗确认后按需下载，全程校验文件大小与 SHA-256；所有推理均在**本地离线完成**，不上传用户隐私内容。
- **多模型离线实时字幕翻译**：
  - 支持 **Hy-MT2 1.8B / 7B**（腾讯混元翻译 GGUF）、**Qwen3.5 4B**（GGUF）以及超轻量高速 **Opus-MT en-zh**（ONNX CTranslate2 量化）。
  - **老旧 CPU 自动兼容**：打包内置 LLamaSharp `AVX2` / `AVX` / `NoAVX` 多指令集原生后端，启动翻译时按当前机器 CPU 特性动态加载最优库，老机器不闪退。
  - **上下文批量预取与低延迟取消**：提前顺延预译后续字幕并 LRU 缓存；切集、快进或关闭字幕时优先队列抢占取消旧推理，保证实时跟播不积压。
- **本地 Whisper 语音识别（ASR 听译生成字幕）**：
  - 内置 `Whisper Small` / `Medium`（基于 Whisper.net），支持无字幕视频离线整片提取音轨导出 `.srt`，以及 **8 秒滑动窗口跟播实时识别**（边看生肉边出英/日语字幕，可再联动 AI 翻译直接出双语，需要支持 AVX2 + FMA 的 CPU）。
- **交互式透明字幕浮层与即时点词查词**：
  - 独立透明叠加层渲染可交互英文/外语字幕，支持鼠标悬停暂停、点击任意单词实时查词，具备词形还原（复数、过去式、进行时与常见不规则变形）及有道词典在线补全与发音试听。

### 6. Jellyfin 媒体服务器无缝融合 + 全快捷键自定义
- **Jellyfin 原生融合**：在设置中绑定 Jellyfin 服务器后，侧栏直接展示远端媒体库，优先调用 `libmpv` 直连原画流（免服务器重编码卡顿，原生直通 `.rmvb` 等格式），并自动向 Jellyfin 回传播放进度与完播状态。
- **40+ 项全快捷键自定义**：播放控制、步进跳转（5s/30s/60s）、单帧步进、倍速、音量、旋转/镜像、画质增强与 AI 字幕开关均可在设置页自由改键与冲突检测。

#### 常用默认快捷键速查
| 按键 | 功能 | 按键 | 功能 |
|---|---|---|---|
| `Space` | 播放 / 暂停 | `Left` / `Right` | 后退 / 前进 5 秒 |
| `Ctrl + Left` / `Ctrl + Right` | 后退 / 前进 30 秒 | `Tab` / `Shift + Tab` | 前进 / 后退 60 秒 |
| `Up` / `Down` | 音量 +5% / -5% | `M` | 静音开关 |
| `Enter` / `F` | 全屏开关 | `T` | 窗口置顶 |
| `C` / `X` / `Z` | 加速 / 减速 / 重置 1.0x | `E` / `B` | 下一帧 / 上一帧 |
| `S` / `J` | 切换字幕轨 / 显示隐藏字幕 | `K` | 切换 AI 字幕翻译 |

---

## 下载与运行（推荐普通用户）

1. 前往本仓库的 **GitHub Releases** 页面，下载最新的自包含压缩包（如 `QQQplayer-v3.2.0-win-x64.zip`）。
2. 解压到任意可写目录（如 `D:\Apps\QQQplayer\`），双击运行 `QQPlayer.App.exe` 即可（支持直接播放本地文件或加入媒体库）。

### 系统要求与可选运行库
- **操作系统**：Windows 10 (1809 / 17763 及以上) 或 Windows 11（64 位 `x64`）。
- **Microsoft Visual C++ 2015–2022 Redistributable (x64)**：启用本地 AI 字幕翻译、Whisper 语音识别或 DirectML RIFE 补帧时必需（缺失时软件会主动给出中文提示）。
- **Microsoft Edge WebView2 Runtime**：仅播放 Flash (`.swf`) 课件时需要（Windows 11 默认已预装）。
- **GPU（可选）**：开启 RTX 超分（NVIDIA）或高帧率 DirectML RIFE AI 补帧建议配备支持 Direct3D 12 的独立显卡。

---

## 从源码构建

### 1. 环境准备
- Windows 10/11 (`x64`)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（或更高兼容版本的 .NET SDK）
- 放置 `libmpv-2.dll`（本仓库因体积与许可原因不提交该二进制文件）：
  1. 从 [shinchiro/mpv-winbuild-cmake](https://github.com/shinchiro/mpv-winbuild-cmake/releases) 下载 `mpv-dev-x86_64-...` 压缩包。
  2. 提取其中的 `libmpv-2.dll` 并放入：
     ```text
     QQPlayer.Playback/native/win-x64/libmpv-2.dll
     ```

> **提示**：根目录 `NuGet.Config` 默认配置为官方源 `https://api.nuget.org/v3/index.json`。如国内网络环境还原较慢，可按需在本地临时配置 NuGet 镜像源。

### 2. 构建、测试与打包发布

```powershell
# Debug 构建全解决方案
dotnet build QQPlayer.sln -c Debug --nologo

# Release 构建全解决方案
dotnet build QQPlayer.sln -c Release --nologo

# 运行核心层、数据库与 GPU/播放管线自测（QQPlayer.Verify）
dotnet run --project QQPlayer.Verify -c Debug --no-build

# 生成自包含 Win-x64 Release 发布目录
dotnet publish QQPlayer.App/QQPlayer.App.csproj -c Release -r win-x64 --nologo
```

构建脚本说明：
- 根目录提供 [run.bat](run.bat)，可一键编译并启动最新 `Debug` 版本。
- `Directory.Build.targets` 默认不会修改 [version.props](version.props)；仅显式传入 `-p:AutoIncrementVersionEnabled=true` 时才自动递增补丁版本号。

---

## 项目结构

```text
QQPlayer.sln
├─ QQPlayer.App/        # WinUI 3 桌面应用（视图、ViewModel、透明字幕/控制条浮层、AI 服务、Flash 引擎）
├─ QQPlayer.Core/       # 核心业务逻辑（媒体库扫描、缩略图管理、词典查词、快捷键、Jellyfin 客户端）
├─ QQPlayer.Playback/   # 播放引擎（libmpv P/Invoke 封装、增强管线、HLSL 光流 & DirectML RIFE 插帧）
├─ QQPlayer.Data/       # SQLite 数据库上下文、实体与 EF Core 迁移
└─ QQPlayer.Verify/     # 核心层、SQLite、字幕及 GPU/播放管线自动化验证套件
```

---

## 第三方开源组件与许可说明

本项目源代码采用 MIT 协议开源，构建与运行过程依赖以下开源/第三方组件：

| 组件 | 用途 | 许可参考 |
|---|---|---|
| [libmpv](https://mpv.io/) / [FFmpeg](https://ffmpeg.org/) | 音视频解码、渲染与音轨/缩略图提取 | GPLv2+ / LGPLv2.1+（随 Release 分发的 `libmpv-2.dll` 遵循其各自开源协议） |
| [Ruffle](https://ruffle.rs/) | Flash (`.swf`) WASM 播放兼容 | MIT / Apache-2.0 |
| [LLamaSharp](https://github.com/SciSharp/LLamaSharp) / [llama.cpp](https://github.com/ggml-org/llama.cpp) | 本地 GGUF 字幕翻译推理 | MIT |
| [Whisper.net](https://github.com/sandrohanea/whisper.net) / [whisper.cpp](https://github.com/ggml-org/whisper.cpp) | 本地语音识别生成字幕 | MIT |
| [ONNX Runtime DirectML](https://onnxruntime.ai/) | RIFE 补帧与 Opus-MT 推理 | MIT |
| [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) | Direct3D 11/12 & DXGI 互操作 | MIT |
| [Windows App SDK](https://github.com/microsoft/WindowsAppSDK) / WinUI 3 | 桌面端 UI 框架 | MIT / Microsoft 软件许可 |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM 基础设施 | MIT |

> **分发说明**：本仓库源码基于 MIT 许可；如对外分发包含 GPL 构建版本 `libmpv-2.dll` 的二进制发行包，请注意遵守 `libmpv` 与 `FFmpeg` 的相应许可证要求并保留其源码/许可声明。

---

## 友情链接

- [LINUX DO — 新的理想型社区](https://linux.do/)

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
