# QQQplayer — Win11 本地视频播放器 设计方案

> 基于开源播放内核（libmpv / FFmpeg）的 Win11 本地视频播放器。
> 目标：解决现有播放器「界面难看、没有媒体库」的痛点，提供类 Plex / OPlayer 的媒体库体验。

## 1. 产品定位与目标

| 目标 | 说明 |
|------|------|
| 媒体库 | 将本地目录加入媒体库，界面内浏览目录与媒体文件 |
| 兼容性 | 覆盖主流容器/编码/字幕（MP4/MKV/AVI/TS/FLV、HEVC/AV1/VP9、内嵌+外挂字幕） |
| 性能 | GPU 硬解 + 低延迟渲染，纯软件解码兜底 |
| 播放进度 | 记录每个文件的播放进度，支持续播 |
| 界面 | 现代优雅，原生 Win11 Fluent/Mica 风格 |
| 开发体验 | 可 vibe coding（AI 辅助开发） |
| NVIDIA 增强 | 兼容 RTX 超分（VSR）与帧插入（RIFE 插帧） |

## 2. 总体架构

```
┌─────────────────────────────────────────────────┐
│              界面层 (UI Layer)                    │
│   媒体库 | 播放页 | 设置 | 海报墙/列表              │
├─────────────────────────────────────────────────┤
│            应用逻辑层 (App Core)                   │
│  MediaLibrary │ PlaybackManager │ History         │
├─────────────────────────────────────────────────┤
│            服务层 (Services)                      │
│  目录扫描/文件监听 │ SQLite 索引 │ 缩略图/元数据      │
├─────────────────────────────────────────────────┤
│            播放引擎 (Playback)                    │
│  libmpv (ffmpeg)  ←  增强管线(超分/插帧)           │
└─────────────────────────────────────────────────┘
```

- 视频帧**不进入** UI 进程，libmpv 直接通过 HWND 呈现（`vo=gpu-next`，`gpu-api=d3d11`）。
- UI 与播放引擎通过命令接口解耦，业务规则（进度、标题清洗、续播策略、扩展名白名单）集中在宿主与共享策略层。

## 3. 技术选型

| 模块 | 技术 | 理由 |
|------|------|------|
| 语言/框架 | **C# + .NET 8 + WinUI 3 (Windows App SDK)** | 原生 Fluent、Mica/亚克力材质，Win11 观感最正，性能好，AI 生成友好 |
| 播放内核 | **libmpv**（内嵌 FFmpeg） | 兼容性最好，硬件解码，可编程 |
| 渲染 | **D3D11**（`gpu-api=d3d11`，`vo=gpu-next`） | 硬解 + 零拷贝，配合 NVDEC |
| 数据库 | **SQLite**（`Microsoft.Data.Sqlite` + EF Core） | 轻量、单文件、可迁移 |
| 文件监听 | `FileSystemWatcher` | 实时同步媒体库变更 |
| 缩略图 | 视频抽帧（libmpv/ffmpeg 帧截图） | 海报墙封面与进度角标 |
| 元数据 | TMDB API（可选） | 海报/简介增强 |
| MVVM | `CommunityToolkit.Mvvm` | 标准 MVVM 基建 |
| 打包 | MSIX + 自包含 .NET 8 | 免运行时依赖 |

### 备选栈（未采用）

- **Tauri v2 + React/Vue + Rust(libmpv-rs)**：web UI 自由度最高、体积小，但视频渲染需自桥接，性能与原生有差距。
- **Electron + React**：生态最熟，但体积大、视频渲染开销高。

## 4. 关键技术点落地方案

### 4.1 媒体兼容性
- 直接复用 libmpv（内置 FFmpeg），支持主流容器、编码、字幕、音轨选择，无需直接调用 FFmpeg API。
- 内置 mpv 静态构建（`libmpv-2.dll`），通过 C# 绑定调用。

### 4.2 播放性能
- 硬件解码：`hwdec=nvdec`（NVIDIA）优先，回退 `d3d11va`，再回退纯软件解码。
- 渲染：`vo=gpu-next` + `gpu-api=d3d11`。
- 提供「性能 / 兼容」双模式，兼容模式用纯软件解码兜底。

### 4.3 播放进度记录（续播）
- `PlaybackHistory` 表记录 `position / duration / lastPlayedAt / completed`。
- 播放中定时（约 5s）写库，退出时保存，播完置 `completed`。
- 打开媒体条目时检测历史，提示「从上次位置继续」。
- `save-position-on-quit=no`，进度完全由 SQLite 管理。

### 4.4 现代优雅界面
- WinUI 3 `MicaBackdrop` / `AcrylicBrush` + `NavigationView` 侧栏。
- 媒体库视图：**网格海报墙 / 列表** 双模式；卡片带缩略图、时长、底部进度角标（类 Plex）。
- 播放页：无边框悬浮控制条（鼠标移动浮现）。

### 4.5 NVIDIA RTX 超分 + 帧插入
增强管线，播放页提供「增强」悬浮面板：`超分开关 / 插帧档位(关-标准-流畅)`，动态改 mpv 属性。

**超分（RTX VSR）**
- 通过 mpv `d3d11vpp`（Direct3D11 视频处理器）滤镜触发，NVIDIA 驱动开启 VSR 后自动介入——最稳、零额外依赖。
- 进阶：接 NVIDIA **RTX Video Enhancement SDK**（需自控强度/独立于驱动开关）。

**帧插入（RIFE 真插帧）**
```
libmpv ──vf=vapoursynth──> VapourSynth 脚本 ──> vs-rife (TensorRT / NCNN)
                                                     │
                                              NVIDIA GPU (CUDA/Vulkan)
```
- 优先 **TensorRT RIFE**（N 卡吞吐最高），备选 `rife-ncnn-vulkan`（免编译、易 vibe）。
- 通过 mpv `vf=vapoursynth` 滤镜挂载。

> 注意：两项增强作为 P3 独立验证，先做通 `d3d11vpp` 超分，RIFE 插帧预留接口。

## 5. 数据模型（SQLite）

```
MediaFile(id, path, fileName, ext, size, duration, width, height,
          videoCodec, audioCodec, addedAt, modifiedAt)
LibraryFolder(id, path, recursive, isActive)
MediaFolder(id, libraryId, path)          -- 媒体库内子目录
PlaybackHistory(id, mediaId, position, duration, lastPlayedAt, completed)
Thumbnail(id, mediaId, path, source)      -- 抽帧/封面缓存
Metadata(id, mediaId, title, year, posterUrl, ...)  -- 可选 TMDB
```

## 6. 项目结构

```
QQPlayer/
├─ QQPlayer.App/            # WinUI 3 应用
│  ├─ Views/                # 媒体库页、播放页、设置页
│  ├─ ViewModels/           # MVVM
│  └─ Controls/             # 海报卡片、播放控制条
├─ QQPlayer.Core/           # 逻辑层：库、扫描、历史
├─ QQPlayer.Playback/       # libmpv 封装、增强管线
└─ QQPlayer.Data/           # SQLite、实体、迁移
```

## 7. 开发里程碑

| 阶段 | 内容 |
|------|------|
| P0 MVP | libmpv 嵌入 + 基本播放 + 打开文件 |
| P1 媒体库 | 目录扫描/监听 + SQLite 索引 + 网格海报墙 + 续播 |
| P2 界面打磨 | Mica、无边框控制条、列表/海报切换、进度角标 |
| P3 增强 | 硬解优化 → d3d11vpp 超分 → RIFE 插帧 |
| P4 元数据 | TMDB 海报/简介（可选） |

## 8. 约束与边界

- 视频帧不进入 WebView/UI，libmpv 通过 HWND 呈现。
- UI 仅通过命令接口与播放引擎交互，业务规则集中在宿主（Rust/C#）与共享策略模块。
- v1 不做 TMDB 抓取、不跑媒体服务器、不实现 NVAPI 滑块（档 B）。
- 启用 RTX 插帧时，设置 mpv `interpolation=no`。
- 非 NVIDIA GPU 隐藏 RTX 相关设置。
- 产品名：**QQQplayer**。
