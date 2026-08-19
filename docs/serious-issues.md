# Qplayer 严重问题审查

> 范围：崩溃、死锁、数据丢失、资源泄漏、大库卡死、安全与自动下载风险。  
> 不包含代码风格、命名、小优化。  
> 依据当前代码静态审查，未经低配机长时间压测。

**总体判断：** 能播、能扫库，但有几处会在真实使用里爆——尤其是退出进程、大媒体库、以及本地模型自动下载。

建议处理顺序：

1. ~~退出生命周期（卡死 / 残留进程）~~ **已修**
2. ~~下载确认 + 校验（误下数 GB、磁盘、供应链）~~ **已修**
3. ~~海报虚拟化（大库直接卡死）~~ **已修**
4. ~~启动不要全表 Cleanup~~ **已修**
5. ~~WebView2 懒加载~~ **已修**
6. 播放中暂停扫库 / 抽封面

---

## 1. 退出时可能卡死或泄漏原生句柄（高）

`App.OnWindowClosed` 在 UI 线程上 `Task.Run(Teardown).Wait(2秒)`，而 `PlaybackManager.Dispose` 会：

1. `_playbackGate.Wait()`（无超时）
2. `GetResult()` 等进度写库
3. `_player.Dispose()` → mpv 事件线程最多再 `Join(5秒)`，超时会 **抛异常且不销毁 native handle**

```csharp
// QQPlayer.App/App.xaml.cs
Task.Run(Teardown).Wait(TimeSpan.FromSeconds(2));
```

```csharp
// QQPlayer.Playback/PlaybackManager.cs — Dispose
_playbackGate.Wait();
DrainProgressWritesAsync(CancellationToken.None).GetAwaiter().GetResult();
_player.Dispose();
```

```csharp
// QQPlayer.Playback/MpvInstance.cs — Dispose
if (thread is not null && thread.IsAlive && !thread.Join(TimeSpan.FromSeconds(5)))
    throw new TimeoutException("mpv event pump did not stop; native handle was left alive to avoid use-after-free");
```

2 秒等不完就放弃，mpv / 翻译模型 / WebView2 可能还活着，表现为关窗口后进程不退出、任务管理器里残留。

**改法：** 退出不要在 UI 线程 `Wait`；`Dispose` 全部加超时；pump 超时也要 `mpv_terminate_destroy`，不要抛完把句柄留下。

---

## 2. 开启翻译会默默下 1～4 GB，无确认、无校验（高）

用户一点「开启」，没有二次确认就会下载 Q4_K_M GGUF：

| 模型 | 大约大小 |
|------|----------|
| Hy-MT2 1.8B | 1.1 GB |
| Qwen3.5 4B | 2.6 GB |
| Hy-MT2 7B | 4.4 GB |

实现见 `SubtitleTranslationService.EnsureReadyAsync`、`SubtitleModelDownloader`。

风险：

- 没有 SHA256，只检查文件头是不是 `GGUF`。被劫持的镜像或错误文件也能加载进进程。
- 磁盘空间不足时可能把盘写满。
- Hugging Face / hf-mirror 失败时状态文案不够醒目。

**改法：** 下载前弹窗写明大小；校验官方 hash；磁盘剩余不足则拒绝。

---

## 3. 启动时把整个媒体库装进内存，还可能误删索引（高）

每次启动都会跑 `CleanupOrphanFilesAsync`：

```csharp
// QQPlayer.Core/Services/MediaLibraryService.cs
var allMedia = await db.MediaFiles.ToListAsync(ct);
```

几万条片子时启动会卡、内存尖峰。归属判断失败的文件会被 **从库里删掉**（磁盘文件还在，但进度 / 封面索引没了）。

调用链：`App.OnLaunched` → `RestoreLibraryAsync` → `CleanupOrphanFilesAsync`。

**改法：** 启动不要全表扫描；清理改成按 `LibraryFolderId` 分批，或做成手动「修复媒体库」。

---

## 4. 海报墙没有虚拟化，大文件夹会卡死界面（高）

`LibraryView` 用 `ScrollViewer` 包 `ItemsRepeater`（目录 + 海报 + 列表）。这种结构 **不会回收看不见的卡片**。

一个目录几百个视频会一次创建几百个 `PosterCard` 并加载缩略图，4～8GB 机器上会明显卡甚至 OOM。

**改法：** 去掉外层 ScrollViewer，让 GridView / ListView 自己滚并虚拟化；或分页。

---

## 5. 进播放页就初始化 WebView2（中高）

```csharp
// QQPlayer.App/Views/PlayerView.xaml.cs
_ = _flashEngine.InitializeAsync(FlashWebView);
```

播普通视频也会拉起 Edge WebView2（大约再占 80～200MB），且 `NavigationCacheMode="Required"`，退出播放页也不释放。低配上很亏。

**改法：** 只有打开 SWF 时再 `EnsureCoreWebView2Async`。

---

## 6. 后台抽封面 / 扫库和播放抢 CPU（中高）

启动就会 `StartBackgroundThumbnailGeneration`。探测和缩略图各 2 个 **软解** mpv（`hwdec=no`）。

正在播放时加文件夹或首次扫库，双核 / 四核机会掉帧、风扇狂转。翻译模型也是 CPU 推理，会叠在一起。

**改法：** 播放中暂停抽封面；翻译改后台低优先级；扫库可取消。

---

## 7. 「删除硬盘文件夹」先删盘再改库（中）

```csharp
// QQPlayer.Core/Services/MediaLibraryService.cs — DeleteDiskDirectoryAsync
Directory.Delete(path, true);
await RemoveDirectoryFromLibraryAsync(...);
```

盘上的东西已经没了，后面数据库若失败，库里还挂着幽灵条目，文件却回不来。有确认框，但仍是危险顺序。

**改法：** 能的话先卸索引再删盘，或删盘失败不要假装成功。

---

## 8. Jellyfin 默认忽略证书错误（中）

```csharp
// QQPlayer.Core/Services/AppSettings.cs
public bool JellyfinIgnoreCertificateErrors { get; set; } = true;
```

`JellyfinClient.RecreateHttp` 在开启时会 `ServerCertificateCustomValidationCallback = (_, _, _, _) => true`。

默认信任任意 HTTPS，中间人可以拿到访问令牌。局域网自签常见，但默认应该是关，让用户自己打开。

---

## 9. 每次编译自动改 `version.props`（中，开发侧）

`Directory.Build.targets` 里 `AutoIncrementVersion` 在每次 `BeforeBuild` 都会 bump 补丁号并写回文件。

后果：脏 git、版本和功能无关、本地 / AI 验证编译都会改版本。不是运行时崩溃，但会持续制造混乱。

---

## 10. 监听删除不区分归属（中，规模上去会踩）

`FileSystemWatcher.Deleted` 直接 `RemoveFileAsync`，按 `PathKey` 全局删一条。

现在跨库不允许文件夹重叠，暂时还好；以后若允许子目录迁库，A 库的递归监听会把 B 库的文件索引删掉。

**改法：** 删除前用 `FindOwner`，不是本 watcher 的根就忽略。

---

## 相对没那么急、但会拖体验

| 问题 | 影响 |
|------|------|
| `LibraryChanged` 会同时刷新首页、侧栏、媒体库 | 扫库时界面反复重载 |
| 翻译模型常驻 CPU、无 GPU 卸载 | 7B 在 8GB 机器上和播放抢内存 |
| mpv 事件在 pump 线程回调 | 大部分已 `TryEnqueue`，以后新 handler 也必须切 UI 线程 |
| EF `StartsWith` 走 SQLite `LIKE` | 一般 ASCII 路径没问题，混合斜杠 / 大小写仍可能漏 |

---

## 代码锚点速查

| 问题 | 主要位置 |
|------|----------|
| 退出 Wait / mpv 句柄 | `QQPlayer.App/App.xaml.cs`，`PlaybackManager.Dispose`，`MpvInstance.Dispose` |
| 自动下载 | `SubtitleTranslationService.EnsureReadyAsync`，`SubtitleModelDownloader` |
| 启动全表清理 | `MediaLibraryService.CleanupOrphanFilesAsync`，`App.RestoreLibraryAsync` |
| 无虚拟化 | `QQPlayer.App/Views/LibraryView.xaml`（`LibraryScroller` + `ItemsRepeater`） |
| WebView2 | `PlayerView.xaml.cs` `OnLoaded` |
| 抽封面抢核 | `MediaLibraryService.StartBackgroundThumbnailGeneration`，`MpvThumbnailExtractor` |
| 先删盘 | `MediaLibraryService.DeleteDiskDirectoryAsync` |
| 忽略证书 | `AppSettings.JellyfinIgnoreCertificateErrors`，`JellyfinClient.RecreateHttp` |
| 自动版本 | `Directory.Build.targets` `AutoIncrementVersion` |
| Watcher 误删 | `MediaLibraryService.StartWatcherAsync` → `RemoveFileAsync` |
