using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;

namespace QQPlayer.App.Controls;

public static class PlayerContextMenuBuilder
{
    public static MenuFlyout Build(PlayerViewModel vm, Action? openFileAction = null, Action? openSettingsAction = null, Action? showMediaInfoAction = null, Action? backAction = null)
    {
        var flyout = new MenuFlyout();
        ApplyOverlayPresenterStyle(flyout);

        var isFlash = vm.IsFlashActive;
        var hasMedia = vm.HasMedia;

        // 1. Header: Media Title
        if (!string.IsNullOrEmpty(vm.CurrentTitle))
        {
            var headerItem = CreateItem($"🎬  {vm.CurrentTitle}", glyph: null, enabled: false);
            headerItem.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            flyout.Items.Add(headerItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        // 2. Playback Controls Submenu
        var playSub = CreateSubItem("播放控制", "\uE768");
        {
            var playPauseItem = CreateItem(vm.IsPlaying ? "暂停" : "播放", vm.IsPlaying ? "\uE769" : "\uE768", () => vm.PlayPauseCommand.Execute(null), "空格");
            var stopItem = CreateItem("停止", "\uE71A", () =>
            {
                vm.PlayPauseCommand.Execute(null);
                vm.SeekToCommand.Execute(0);
            });
            var replayItem = CreateItem("重新播放", "\uE72C", () => vm.Replay());
            playSub.Items.Add(playPauseItem);
            playSub.Items.Add(stopItem);
            playSub.Items.Add(replayItem);
            playSub.Items.Add(new MenuFlyoutSeparator());

            var prevItem = CreateItem("上一个视频", "\uE892", () => vm.PlayPreviousCommand.Execute(null), "P", enabled: vm.CanPlayPrevious);
            var nextItem = CreateItem("下一个视频", "\uE893", () => vm.PlayNextCommand.Execute(null), "N", enabled: vm.CanPlayNext);
            playSub.Items.Add(prevItem);
            playSub.Items.Add(nextItem);
            playSub.Items.Add(new MenuFlyoutSeparator());

            // Skip backward
            var rewindSub = CreateSubItem("快退", "\uEB9E");
            int[] skipTimes = [5, 10, 30, 60];
            foreach (var s in skipTimes)
            {
                var isLarge = s == vm.SkipLargeSeconds;
                var isExtra = s == vm.SkipExtraLargeSeconds;
                var isDefault = s == vm.SkipBackwardSeconds;
                var label = (isDefault, isLarge, isExtra) switch
                {
                    (true, true, _) => $"{s} 秒 (当前默认 / 大快退)",
                    (true, false, _) => $"{s} 秒 (当前默认)",
                    (false, true, _) => $"{s} 秒 (大快退)",
                    (false, false, true) => $"{s} 秒 (超长快退)",
                    _ => $"{s} 秒"
                };
                var shortcut = isLarge ? "Ctrl+←" : (isExtra ? "Shift+Tab" : null);
                rewindSub.Items.Add(CreateItem(label, null, () => vm.SkipCommand.Execute(-s), shortcut));
            }
            playSub.Items.Add(rewindSub);

            // Skip forward
            var forwardSub = CreateSubItem("快进", "\uEB9D");
            foreach (var s in skipTimes)
            {
                var isLarge = s == vm.SkipLargeSeconds;
                var isExtra = s == vm.SkipExtraLargeSeconds;
                var isDefault = s == vm.SkipForwardSeconds;
                var label = (isDefault, isLarge, isExtra) switch
                {
                    (true, true, _) => $"{s} 秒 (当前默认 / 大快进)",
                    (true, false, _) => $"{s} 秒 (当前默认)",
                    (false, true, _) => $"{s} 秒 (大快进)",
                    (false, false, true) => $"{s} 秒 (超长快进)",
                    _ => $"{s} 秒"
                };
                var shortcut = isLarge ? "Ctrl+→" : (isExtra ? "Tab" : null);
                forwardSub.Items.Add(CreateItem(label, null, () => vm.SkipCommand.Execute(s), shortcut));
            }
            playSub.Items.Add(forwardSub);

            if (!isFlash)
            {
                var stepSub = CreateSubItem("逐帧步进", "\uE8D4");
                stepSub.Items.Add(CreateItem("上一帧", null, () => vm.StepFrame(false)));
                stepSub.Items.Add(CreateItem("下一帧", null, () => vm.StepFrame(true)));
                playSub.Items.Add(stepSub);
            }

            playSub.Items.Add(new MenuFlyoutSeparator());

            // Playback speed
            var speedSub = CreateSubItem("播放速度", "\uE823");
            double[] speeds = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0];
            foreach (var sp in speeds)
            {
                var isCurrent = Math.Abs(vm.Speed - sp) < 0.01;
                var text = sp == 1.0 ? "1.0× (正常)" : $"{sp:0.##}×";
                if (isCurrent) text = "✓ " + text;
                speedSub.Items.Add(CreateItem(text, null, () => vm.Speed = sp));
            }
            speedSub.Items.Add(new MenuFlyoutSeparator());
            speedSub.Items.Add(CreateItem("加速 (+0.1×)", null, () => vm.Speed = Math.Min(4.0, Math.Round(vm.Speed + 0.1, 1))));
            speedSub.Items.Add(CreateItem("减速 (-0.1×)", null, () => vm.Speed = Math.Max(0.25, Math.Round(vm.Speed - 0.1, 1))));
            speedSub.Items.Add(CreateItem("重置速度 (1.0×)", null, () => vm.Speed = 1.0));
            playSub.Items.Add(speedSub);
        }
        flyout.Items.Add(playSub);

        // 3. Aspect Ratio (画面比例)
        if (!isFlash)
        {
            var aspectSub = CreateSubItem("画面比例", "\uE790");
            var currentAspect = vm.AspectRatio;
            (string Label, string Value)[] ratios = [
                ("原始 / 默认比例 (Auto)", "auto"),
                ("16:9 (宽屏)", "16:9"),
                ("4:3 (标准)", "4:3"),
                ("21:9 (超宽电影)", "21:9"),
                ("16:10 (电脑屏幕)", "16:10"),
                ("1:1 (正方形)", "1:1"),
                ("铺满窗口 (拉伸)", "stretch")
            ];
            foreach (var r in ratios)
            {
                var isCur = string.Equals(currentAspect, r.Value, StringComparison.OrdinalIgnoreCase);
                aspectSub.Items.Add(CreateItem(isCur ? "✓ " + r.Label : r.Label, null, () => vm.SetAspectRatio(r.Value)));
            }
            flyout.Items.Add(aspectSub);
        }

        // 4. Video Rotation & Flip (画面旋转与翻转)
        if (!isFlash)
        {
            var rotateSub = CreateSubItem("画面旋转与翻转", "\uE7AD");
            var rot = vm.Rotation;
            (string Label, int Deg)[] rotList = [
                ("正常 (0°)", 0),
                ("顺时针旋转 90°", 90),
                ("旋转 180°", 180),
                ("顺时针旋转 270°", 270)
            ];
            foreach (var r in rotList)
            {
                var isCur = rot == r.Deg;
                rotateSub.Items.Add(CreateItem(isCur ? "✓ " + r.Label : r.Label, null, () => vm.SetRotation(r.Deg)));
            }
            rotateSub.Items.Add(new MenuFlyoutSeparator());
            var hFlipItem = CreateToggleItem("水平翻转 (左右镜像)", vm.IsHorizontalFlip, () => vm.ToggleHorizontalFlip());
            var vFlipItem = CreateToggleItem("垂直翻转 (上下翻转)", vm.IsVerticalFlip, () => vm.ToggleVerticalFlip());
            rotateSub.Items.Add(hFlipItem);
            rotateSub.Items.Add(vFlipItem);
            flyout.Items.Add(rotateSub);
        }

        // 5. Video Enhancements & Quality (画质与画面增强)
        if (!isFlash)
        {
            var enhanceSub = CreateSubItem("画质增强", "\uE950");
            if (vm.HasNvidiaGpu)
            {
                enhanceSub.Items.Add(CreateToggleItem("一键最强画质 (超分+RIFE AI插帧)  [Q]", vm.IsMaxQualityEnabled, () => vm.ToggleMaxQuality()));
                enhanceSub.Items.Add(new MenuFlyoutSeparator());
                enhanceSub.Items.Add(CreateToggleItem("RTX 超分辨率 (VSR)", vm.IsUpscaleEnabled, () => vm.IsUpscaleEnabled = !vm.IsUpscaleEnabled));
                enhanceSub.Items.Add(CreateToggleItem("RTX Video HDR", vm.IsHdrEnabled, () => vm.IsHdrEnabled = !vm.IsHdrEnabled));
                enhanceSub.Items.Add(new MenuFlyoutSeparator());
            }

            // Interpolation
            var interpSub = CreateSubItem("运动插帧", "\uE714");
            interpSub.Items.Add(CreateItem(vm.InterpolationLevel == 0 ? "✓ 关闭" : "关闭", null, () => vm.InterpolationLevel = 0));
            interpSub.Items.Add(CreateItem(vm.InterpolationLevel == 1 ? "✓ 基础平滑 (Oversample)" : "基础平滑 (Oversample)", null, () => vm.InterpolationLevel = 1));
            interpSub.Items.Add(CreateItem(vm.InterpolationLevel == 2 ? "✓ 高刷平滑 (Mitchell)" : "高刷平滑 (Mitchell)", null, () => vm.InterpolationLevel = 2));
            interpSub.Items.Add(new MenuFlyoutSeparator());
            interpSub.Items.Add(CreateItem(vm.InterpolationLevel == 3 ? "✓ ⚡ GPU 极速光流插帧 (全显卡·免模型)" : "⚡ GPU 极速光流插帧 (全显卡·免模型)", null, () => vm.InterpolationLevel = 3));
            var rifeSub = CreateSubItem("🧠 DirectML RIFE AI 插帧 (零拷贝)");
            var isRife = vm.InterpolationLevel == 4;
            var mode = vm.RifeTargetMode;
            rifeSub.Items.Add(CreateItem(isRife && mode == "2x" ? "✓ 2× 原帧倍频 (24→48, 30→60)" : "2× 原帧倍频 (24→48, 30→60)", null, () => vm.SetRifeTargetMode("2x")));
            rifeSub.Items.Add(CreateItem(isRife && (mode == "60" || string.IsNullOrEmpty(mode)) ? "✓ 60 FPS (标准流畅)" : "60 FPS (标准流畅)", null, () => vm.SetRifeTargetMode("60")));
            rifeSub.Items.Add(CreateItem(isRife && mode == "120" ? "✓ 120 FPS (高刷显示器)" : "120 FPS (高刷显示器)", null, () => vm.SetRifeTargetMode("120")));
            rifeSub.Items.Add(CreateItem(isRife && mode == "144" ? "✓ 144 FPS (电竞高刷)" : "144 FPS (电竞高刷)", null, () => vm.SetRifeTargetMode("144")));
            rifeSub.Items.Add(CreateItem(isRife && mode == "display" ? "✓ 匹配显示器刷新率" : "匹配显示器刷新率", null, () => vm.SetRifeTargetMode("display")));
            interpSub.Items.Add(rifeSub);
            enhanceSub.Items.Add(interpSub);

            // Hardware decoding
            var decodeSub = CreateSubItem("硬件解码", "\uE770");
            decodeSub.Items.Add(CreateItem(vm.DecodeModeIndex == 0 ? "✓ 自动 (NVDEC→D3D11VA→软解)" : "自动 (NVDEC→D3D11VA→软解)", null, () => vm.DecodeModeIndex = 0));
            decodeSub.Items.Add(CreateItem(vm.DecodeModeIndex == 1 ? "✓ NVDEC (NVIDIA)" : "NVDEC (NVIDIA)", null, () => vm.DecodeModeIndex = 1));
            decodeSub.Items.Add(CreateItem(vm.DecodeModeIndex == 2 ? "✓ D3D11VA" : "D3D11VA", null, () => vm.DecodeModeIndex = 2));
            decodeSub.Items.Add(CreateItem(vm.DecodeModeIndex == 3 ? "✓ 纯软件解码" : "纯软件解码", null, () => vm.DecodeModeIndex = 3));
            enhanceSub.Items.Add(decodeSub);

            flyout.Items.Add(enhanceSub);
        }

        // 6. Audio Submenu (声音与音轨)
        var audioSub = CreateSubItem("声音与音轨", "\uE8D6");
        {
            if (!isFlash)
            {
                var trackSub = CreateSubItem("音轨选择", "\uE8D6");
                if (vm.AudioTracks.Count == 0)
                {
                    trackSub.Items.Add(CreateItem("无可用音轨", null, null, enabled: false));
                }
                else
                {
                    foreach (var track in vm.AudioTracks)
                    {
                        var isSel = track.Selected;
                        var tId = track.Id;
                        trackSub.Items.Add(CreateItem(isSel ? "✓ " + track.Label : track.Label, null, () => vm.SelectAudioCommand.Execute(tId)));
                    }
                }
                audioSub.Items.Add(trackSub);
                audioSub.Items.Add(new MenuFlyoutSeparator());
            }

            audioSub.Items.Add(CreateItem("增大音量 (+5%)", "\uE995", () => vm.VolumeUpCommand.Execute(null), "↑"));
            audioSub.Items.Add(CreateItem("减小音量 (-5%)", "\uE994", () => vm.VolumeDownCommand.Execute(null), "↓"));
            audioSub.Items.Add(CreateItem("音量 100% (标准)", null, () => vm.Volume = 100));
            audioSub.Items.Add(CreateToggleItem("静音", vm.IsMuted, () => vm.IsMuted = !vm.IsMuted, "\uE74F"));

            if (!isFlash)
            {
                audioSub.Items.Add(new MenuFlyoutSeparator());
                var syncSub = CreateSubItem("音频同步 (延迟)", "\uE916");
                syncSub.Items.Add(CreateItem("提前 0.5 秒 (-0.5s)", null, () => vm.AdjustAudioDelay(-0.5)));
                syncSub.Items.Add(CreateItem("提前 0.1 秒 (-0.1s)", null, () => vm.AdjustAudioDelay(-0.1)));
                syncSub.Items.Add(CreateItem("延后 0.1 秒 (+0.1s)", null, () => vm.AdjustAudioDelay(0.1)));
                syncSub.Items.Add(CreateItem("延后 0.5 秒 (+0.5s)", null, () => vm.AdjustAudioDelay(0.5)));
                syncSub.Items.Add(CreateItem("重置同步 (0.0s)", null, () => vm.ResetAudioDelay()));
                audioSub.Items.Add(syncSub);
            }
        }
        flyout.Items.Add(audioSub);

        // 7. Subtitles Submenu (字幕)
        if (!isFlash)
        {
            var subSub = CreateSubItem("字幕设置", "\uED1E");
            {
                var trackSub = CreateSubItem("字幕选择", "\uED1E");
                var anySubSelected = vm.SubtitleTracks.Any(t => t.Selected);
                trackSub.Items.Add(CreateItem(!anySubSelected ? "✓ 关闭字幕" : "关闭字幕", null, () => vm.SelectSubtitleCommand.Execute(0)));
                foreach (var track in vm.SubtitleTracks)
                {
                    var isSel = track.Selected;
                    var tId = track.Id;
                    trackSub.Items.Add(CreateItem(isSel ? "✓ " + track.Label : track.Label, null, () => vm.SelectSubtitleCommand.Execute(tId)));
                }
                subSub.Items.Add(trackSub);
                subSub.Items.Add(CreateItem("加载外部字幕文件…", "\uE8E5", () => _ = vm.LoadExternalSubtitleAsync()));
                subSub.Items.Add(new MenuFlyoutSeparator());

                // Font size
                var sizeSub = CreateSubItem("字幕字号", "\uE8D2");
                int[] fontSizes = [28, 36, 44, 52, 60, 72, 88];
                string[] sizeLabels = ["28px (小)", "36px (较小)", "44px (标准)", "52px (中)", "60px (大)", "72px (特大)", "88px (超大)"];
                for (var i = 0; i < fontSizes.Length; i++)
                {
                    var sz = fontSizes[i];
                    var lbl = sizeLabels[i];
                    var isCur = vm.SubtitleFontSize == sz || (vm.SubtitleFontSize <= 0 && sz == 44);
                    sizeSub.Items.Add(CreateItem(isCur ? "✓ " + lbl : lbl, null, () => vm.SubtitleFontSize = sz));
                }
                subSub.Items.Add(sizeSub);

                // Subtitle delay
                var syncSub = CreateSubItem("字幕同步 (延迟)", "\uE916");
                syncSub.Items.Add(CreateItem("提前 0.5 秒 (-0.5s)", null, () => vm.AdjustSubtitleDelay(-0.5)));
                syncSub.Items.Add(CreateItem("提前 0.1 秒 (-0.1s)", null, () => vm.AdjustSubtitleDelay(-0.1)));
                syncSub.Items.Add(CreateItem("延后 0.1 秒 (+0.1s)", null, () => vm.AdjustSubtitleDelay(0.1)));
                syncSub.Items.Add(CreateItem("延后 0.5 秒 (+0.5s)", null, () => vm.AdjustSubtitleDelay(0.5)));
                syncSub.Items.Add(CreateItem("重置字幕同步 (0.0s)", null, () => vm.ResetSubtitleDelay()));
                subSub.Items.Add(syncSub);

                subSub.Items.Add(new MenuFlyoutSeparator());
                var aiSub = CreateSubItem("AI 实时翻译字幕", "\uE774");
                aiSub.Items.Add(CreateToggleItem("开启 AI 实时翻译", vm.IsSubtitleTranslationEnabled, () => vm.IsSubtitleTranslationEnabled = !vm.IsSubtitleTranslationEnabled));
                aiSub.Items.Add(new MenuFlyoutSeparator());
                foreach (var opt in SubtitleLlmCatalog.All)
                {
                    var isCur = string.Equals(vm.SubtitleTranslationModel, opt.Id, StringComparison.OrdinalIgnoreCase);
                    var optId = opt.Id;
                    aiSub.Items.Add(CreateItem(isCur ? "✓ " + opt.DisplayName : opt.DisplayName, null, () => vm.SubtitleTranslationModel = optId));
                }
                subSub.Items.Add(aiSub);
                var asrSub = CreateSubItem("自动生成字幕（Whisper）", "\uE8D4");
                asrSub.Items.Add(CreateToggleItem("无字幕时边看边识别（无需在字幕选择里打开）", vm.EnableSubtitleAsr, () =>
                {
                    vm.EnableSubtitleAsr = !vm.EnableSubtitleAsr;
                    try
                    {
                        var store = App.Services.Resolve<QQPlayer.Core.Services.SettingsStore>();
                        var s = store.Load();
                        s.EnableSubtitleAsr = vm.EnableSubtitleAsr;
                        store.Save(s);
                    }
                    catch { }
                }));
                asrSub.Items.Add(new MenuFlyoutSeparator());
                foreach (var opt in WhisperAsrCatalog.All)
                {
                    var isCur = string.Equals(vm.SubtitleAsrModel, opt.Id, StringComparison.OrdinalIgnoreCase);
                    var optId = opt.Id;
                    asrSub.Items.Add(CreateItem(isCur ? "✓ " + opt.DisplayName : opt.DisplayName, null, () =>
                    {
                        vm.SubtitleAsrModel = optId;
                        try
                        {
                            var store = App.Services.Resolve<QQPlayer.Core.Services.SettingsStore>();
                            var s = store.Load();
                            s.SubtitleAsrModel = optId;
                            store.Save(s);
                        }
                        catch { }
                    }));
                }
                asrSub.Items.Add(new MenuFlyoutSeparator());
                asrSub.Items.Add(CreateItem(vm.IsSubtitleAsrRunning ? "正在跟播识别…" : "从当前时间开始识别", "\uE8F4",
                    () => { if (!vm.IsSubtitleAsrRunning) _ = vm.GenerateSubtitlesAsync(); }));
                asrSub.Items.Add(CreateItem("识别整部影片（较慢）", "\uE8F1",
                    () => _ = vm.GenerateFullSubtitlesAsync()));
                subSub.Items.Add(asrSub);
                subSub.Items.Add(CreateToggleItem("智能单词查词模式", vm.IsSubtitleLookupEnabled, () => vm.IsSubtitleLookupEnabled = !vm.IsSubtitleLookupEnabled));
            }
            flyout.Items.Add(subSub);
        }

        // 8. Screenshot Submenu (截屏)
        if (!isFlash && hasMedia)
        {
            var snapSub = CreateSubItem("截屏", "\uE722");
            snapSub.Items.Add(CreateItem("截取当前画面 (保存至图片库)", "\uE722", () => _ = vm.CaptureScreenshotAsync(copyToClipboard: false)));
            snapSub.Items.Add(CreateItem("截取当前画面 (复制到剪贴板)", "\uE77F", () => _ = vm.CaptureScreenshotAsync(copyToClipboard: true)));
            snapSub.Items.Add(CreateItem("截图另存为…", "\uE792", () => _ = vm.SaveScreenshotAsAsync()));
            flyout.Items.Add(snapSub);
        }

        // 9. View & Window Submenu (视图与窗口)
        var viewSub = CreateSubItem("视图与窗口", "\uE740");
        {
            viewSub.Items.Add(CreateItem(vm.IsFullscreen ? "退出全屏" : "全屏", "\uE740", () => vm.ToggleFullscreenCommand.Execute(null), "Enter / F11"));
            viewSub.Items.Add(CreateToggleItem("窗口置顶", vm.IsAlwaysOnTop, () => vm.ToggleAlwaysOnTop(), "\uE718"));
            if (!isFlash)
            {
                viewSub.Items.Add(CreateItem("实时性能信息 (OSD HUD)", "\uE9D9", () => vm.Manager.ToggleStats(), "Shift+I"));
                viewSub.Items.Add(CreateItem("媒体信息与属性…", "\uE946", () => showMediaInfoAction?.Invoke()));
            }
        }
        flyout.Items.Add(viewSub);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // 10. Bottom Utility Actions
        var openFileItem = CreateItem("打开文件…", "\uE8E5", () => openFileAction?.Invoke(), "Ctrl+O");
        flyout.Items.Add(openFileItem);

        var settingsItem = CreateItem("播放设置…", "\uE713", () => openSettingsAction?.Invoke());
        flyout.Items.Add(settingsItem);

        var backItem = CreateItem("返回媒体库", "\uE72B", () => backAction?.Invoke(), "Esc");
        flyout.Items.Add(backItem);

        return flyout;
    }

    private static MenuFlyoutItem CreateItem(string text, string? glyph = null, Action? onClick = null, string? shortcut = null, bool enabled = true)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            IsEnabled = enabled
        };
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            item.Icon = new FontIcon { Glyph = glyph, FontFamily = ThemeManager.SymbolFontFamily };
        }
        if (!string.IsNullOrWhiteSpace(shortcut))
        {
            item.KeyboardAcceleratorTextOverride = shortcut;
        }
        if (onClick is not null)
        {
            item.Click += (_, _) => onClick();
        }
        ApplyOverlayStyle(item, "OverlayMenuFlyoutItemStyle");
        return item;
    }

    private static ToggleMenuFlyoutItem CreateToggleItem(string text, bool isChecked, Action? onToggle = null, string? glyph = null)
    {
        var item = new ToggleMenuFlyoutItem
        {
            Text = text,
            IsChecked = isChecked
        };
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            item.Icon = new FontIcon { Glyph = glyph, FontFamily = ThemeManager.SymbolFontFamily };
        }
        if (onToggle is not null)
        {
            item.Click += (_, _) => onToggle();
        }
        ApplyOverlayStyle(item, "OverlayToggleMenuFlyoutItemStyle");
        return item;
    }

    private static MenuFlyoutSubItem CreateSubItem(string text, string? glyph = null)
    {
        var item = new MenuFlyoutSubItem
        {
            Text = text
        };
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            item.Icon = new FontIcon { Glyph = glyph, FontFamily = ThemeManager.SymbolFontFamily };
        }
        ApplyOverlayStyle(item, "OverlayMenuFlyoutSubItemStyle");
        return item;
    }

    private static void ApplyOverlayPresenterStyle(MenuFlyout flyout)
    {
        if (Application.Current.Resources.TryGetValue("OverlayMenuFlyoutPresenterStyle", out var s) && s is Style style)
            flyout.MenuFlyoutPresenterStyle = style;
    }

    private static void ApplyOverlayStyle(FrameworkElement element, string styleKey)
    {
        if (Application.Current.Resources.TryGetValue(styleKey, out var s) && s is Style style)
            element.Style = style;
        element.RequestedTheme = ElementTheme.Dark;
    }
}
