using System.Text.Json.Serialization;

namespace QQPlayer.Core.Services;

/// <summary>
/// Supported actions for customizable keyboard shortcuts.
/// </summary>
public enum ShortcutAction
{
    // Playback Control
    PlayPause,
    Stop,
    PlayPrevious,
    PlayNext,
    StepForward,
    StepBackward,
    Replay,

    // Seeking & Navigation
    SkipBackward,
    SkipForward,
    SkipLargeBackward,
    SkipLargeForward,
    SkipExtraLargeBackward,
    SkipExtraLargeForward,
    SkipShortBackward,
    SkipShortForward,
    SeekToStart,
    SeekToEnd,

    // Volume & Audio
    VolumeUp,
    VolumeDown,
    ToggleMute,
    CycleAudioTrack,
    AudioDelayPlus,
    AudioDelayMinus,

    // Playback Speed
    SpeedUp,
    SpeedDown,
    ResetSpeed,

    // Video & Display
    ToggleFullscreen,
    ToggleAlwaysOnTop,
    TakeScreenshot,
    Rotate90,
    FlipHorizontal,
    FlipVertical,
    CycleAspectRatio,
    ToggleStats,
    ToggleMaxQuality,

    // Subtitles
    CycleSubtitleTrack,
    ToggleSubtitleVisibility,
    ToggleAiTranslation,
    SubtitleDelayPlus,
    SubtitleDelayMinus,
    SubtitleSizeIncrease,
    SubtitleSizeDecrease,

    // Navigation & Window
    BackToLibrary,
    MinimizeWindow
}

[Flags]
public enum ShortcutModifiers
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4
}

public sealed class ShortcutGesture : IEquatable<ShortcutGesture>
{
    public string Key { get; set; } = string.Empty;
    public ShortcutModifiers Modifiers { get; set; } = ShortcutModifiers.None;

    public ShortcutGesture() { }

    public ShortcutGesture(string key, ShortcutModifiers modifiers = ShortcutModifiers.None)
    {
        Key = NormalizeKeyName(key);
        Modifiers = modifiers;
    }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Key) || Key.Equals("None", StringComparison.OrdinalIgnoreCase);

    public bool Equals(ShortcutGesture? other)
    {
        if (other is null) return false;
        if (IsEmpty && other.IsEmpty) return true;
        return Modifiers == other.Modifiers && string.Equals(Key, other.Key, StringComparison.OrdinalIgnoreCase);
    }

    public override bool Equals(object? obj) => Equals(obj as ShortcutGesture);

    public override int GetHashCode() => HashCode.Combine(Modifiers, Key.ToUpperInvariant());

    public override string ToString()
    {
        if (IsEmpty) return "无";
        var parts = new List<string>();
        if (Modifiers.HasFlag(ShortcutModifiers.Ctrl)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ShortcutModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ShortcutModifiers.Shift)) parts.Add("Shift");
        parts.Add(FormatKeyDisplay(Key));
        return string.Join(" + ", parts);
    }

    public static ShortcutGesture Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text == "无" || text.Equals("None", StringComparison.OrdinalIgnoreCase))
            return new ShortcutGesture("None", ShortcutModifiers.None);

        var tokens = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var mods = ShortcutModifiers.None;
        var key = "None";

        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            if (t.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || t.Equals("Control", StringComparison.OrdinalIgnoreCase))
                mods |= ShortcutModifiers.Ctrl;
            else if (t.Equals("Alt", StringComparison.OrdinalIgnoreCase) || t.Equals("Menu", StringComparison.OrdinalIgnoreCase))
                mods |= ShortcutModifiers.Alt;
            else if (t.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                mods |= ShortcutModifiers.Shift;
            else
                key = t;
        }

        return new ShortcutGesture(key, mods);
    }

    public static string NormalizeKeyName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "None";
        var s = raw.Trim();
        if (s == " " || s.Equals("Space", StringComparison.OrdinalIgnoreCase)) return "Space";
        if (s.Equals("Left", StringComparison.OrdinalIgnoreCase) || s == "←") return "Left";
        if (s.Equals("Right", StringComparison.OrdinalIgnoreCase) || s == "→") return "Right";
        if (s.Equals("Up", StringComparison.OrdinalIgnoreCase) || s == "↑") return "Up";
        if (s.Equals("Down", StringComparison.OrdinalIgnoreCase) || s == "↓") return "Down";
        if (s.Equals("Return", StringComparison.OrdinalIgnoreCase) || s.Equals("Enter", StringComparison.OrdinalIgnoreCase)) return "Enter";
        if (s.Equals("Escape", StringComparison.OrdinalIgnoreCase) || s.Equals("Esc", StringComparison.OrdinalIgnoreCase)) return "Escape";
        if (s.Equals("Prior", StringComparison.OrdinalIgnoreCase) || s.Equals("PageUp", StringComparison.OrdinalIgnoreCase)) return "PageUp";
        if (s.Equals("Next", StringComparison.OrdinalIgnoreCase) || s.Equals("PageDown", StringComparison.OrdinalIgnoreCase)) return "PageDown";
        if (s.Equals("Tab", StringComparison.OrdinalIgnoreCase)) return "Tab";
        if (s.Equals("Add", StringComparison.OrdinalIgnoreCase) || s == "+" || s.Equals("Plus", StringComparison.OrdinalIgnoreCase)) return "Plus";
        if (s.Equals("Subtract", StringComparison.OrdinalIgnoreCase) || s == "-" || s.Equals("Minus", StringComparison.OrdinalIgnoreCase)) return "Minus";
        if (s.Equals("OemPlus", StringComparison.OrdinalIgnoreCase) || s == "=") return "Plus";
        if (s.Equals("OemMinus", StringComparison.OrdinalIgnoreCase) || s == "-") return "Minus";
        if (s.Equals("OemPeriod", StringComparison.OrdinalIgnoreCase) || s == ".") return "Period";
        if (s.Equals("OemComma", StringComparison.OrdinalIgnoreCase) || s == ",") return "Comma";
        if (s.Equals("OemOpenBrackets", StringComparison.OrdinalIgnoreCase) || s == "[") return "OpenBracket";
        if (s.Equals("OemCloseBrackets", StringComparison.OrdinalIgnoreCase) || s == "]") return "CloseBracket";
        return s.ToUpperInvariant();
    }

    public static string FormatKeyDisplay(string key)
    {
        return key switch
        {
            "Space" => "空格 (Space)",
            "Tab" => "Tab",
            "Left" => "←",
            "Right" => "→",
            "Up" => "↑",
            "Down" => "↓",
            "Enter" => "Enter (回车)",
            "Escape" => "Esc",
            "PageUp" => "Page Up",
            "PageDown" => "Page Down",
            "Home" => "Home",
            "End" => "End",
            "Plus" => "+",
            "Minus" => "-",
            "Period" => ".",
            "Comma" => ",",
            "OpenBracket" => "[",
            "CloseBracket" => "]",
            "None" => "无",
            _ => key
        };
    }
}

public sealed class ShortcutDefinition
{
    public ShortcutAction Action { get; init; }
    public string Category { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public IReadOnlyList<ShortcutGesture> DefaultGestures { get; init; } = Array.Empty<ShortcutGesture>();

    public string PrimaryDefaultDisplay => DefaultGestures.Count > 0 ? DefaultGestures[0].ToString() : "无";
    public string AllDefaultsDisplay => DefaultGestures.Count > 0 ? string.Join(" / ", DefaultGestures.Select(g => g.ToString())) : "无";
}

public sealed class ShortcutManager
{
    public static ShortcutManager Instance { get; } = new();

    private readonly object _gate = new();
    private readonly List<ShortcutDefinition> _definitions = new();
    private readonly Dictionary<ShortcutAction, List<ShortcutGesture>> _activeShortcuts = new();

    public event Action? ShortcutsChanged;

    public IReadOnlyList<ShortcutDefinition> Definitions => _definitions;

    public ShortcutManager()
    {
        RegisterDefinitions();
        ResetToDefaults();
    }

    private void RegisterDefinitions()
    {
        // 1. 播放控制 (Playback Control)
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.PlayPause,
            Category = "播放控制",
            DisplayName = "播放 / 暂停",
            Description = "开始或暂停视频播放",
            DefaultGestures = new[] { new ShortcutGesture("Space") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.Stop,
            Category = "播放控制",
            DisplayName = "停止播放",
            Description = "停止当前视频播放",
            DefaultGestures = new[] { new ShortcutGesture("None") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.PlayPrevious,
            Category = "播放控制",
            DisplayName = "上一个视频",
            Description = "播放上一个媒体文件",
            DefaultGestures = new[] { new ShortcutGesture("P"), new ShortcutGesture("PageUp") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.PlayNext,
            Category = "播放控制",
            DisplayName = "下一个视频",
            Description = "播放下一个媒体文件",
            DefaultGestures = new[] { new ShortcutGesture("N"), new ShortcutGesture("PageDown") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.StepForward,
            Category = "播放控制",
            DisplayName = "单帧前进 (步进)",
            Description = "暂停并向前移动一帧画面",
            DefaultGestures = new[] { new ShortcutGesture("E"), new ShortcutGesture("Period") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.StepBackward,
            Category = "播放控制",
            DisplayName = "单帧后退",
            Description = "暂停并向后移动一帧画面",
            DefaultGestures = new[] { new ShortcutGesture("D"), new ShortcutGesture("Comma") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.Replay,
            Category = "播放控制",
            DisplayName = "重新开始播放",
            Description = "跳转到片头 00:00:00 重新播放",
            DefaultGestures = new[] { new ShortcutGesture("Home") }
        });

        // 2. 进度控制 / 跳转 (Seeking & Navigation)
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipBackward,
            Category = "进度控制",
            DisplayName = "快退 (按步长)",
            Description = "倒退指定秒数 (默认 10 秒)",
            DefaultGestures = new[] { new ShortcutGesture("Left") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipForward,
            Category = "进度控制",
            DisplayName = "快进 (按步长)",
            Description = "前进指定秒数 (默认 10 秒)",
            DefaultGestures = new[] { new ShortcutGesture("Right") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipLargeBackward,
            Category = "进度控制",
            DisplayName = "大步快退 (30秒)",
            Description = "倒退大步长时间 (30 秒)",
            DefaultGestures = new[] { new ShortcutGesture("Left", ShortcutModifiers.Ctrl) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipLargeForward,
            Category = "进度控制",
            DisplayName = "大步快进 (30秒)",
            Description = "前进大步长时间 (30 秒)",
            DefaultGestures = new[] { new ShortcutGesture("Right", ShortcutModifiers.Ctrl) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipExtraLargeBackward,
            Category = "进度控制",
            DisplayName = "超长快退 (1分钟)",
            Description = "超长倒退 60 秒 (1分钟)",
            DefaultGestures = new[] { new ShortcutGesture("Tab", ShortcutModifiers.Shift) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipExtraLargeForward,
            Category = "进度控制",
            DisplayName = "超长快进 (1分钟)",
            Description = "超长前进 60 秒 (1分钟)",
            DefaultGestures = new[] { new ShortcutGesture("Tab") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipShortBackward,
            Category = "进度控制",
            DisplayName = "微步快退 (5秒)",
            Description = "精细倒退 5 秒",
            DefaultGestures = new[] { new ShortcutGesture("Left", ShortcutModifiers.Shift) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SkipShortForward,
            Category = "进度控制",
            DisplayName = "微步快进 (5秒)",
            Description = "精细前进 5 秒",
            DefaultGestures = new[] { new ShortcutGesture("Right", ShortcutModifiers.Shift) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SeekToStart,
            Category = "进度控制",
            DisplayName = "跳转至片头",
            Description = "快速跳到视频最开头",
            DefaultGestures = new[] { new ShortcutGesture("None") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SeekToEnd,
            Category = "进度控制",
            DisplayName = "跳转至片尾",
            Description = "快速跳到视频结尾",
            DefaultGestures = new[] { new ShortcutGesture("End") }
        });

        // 3. 音量与音频 (Volume & Audio)
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.VolumeUp,
            Category = "音量与音频",
            DisplayName = "增加音量",
            Description = "音量增加 5%",
            DefaultGestures = new[] { new ShortcutGesture("Up") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.VolumeDown,
            Category = "音量与音频",
            DisplayName = "减小音量",
            Description = "音量减小 5%",
            DefaultGestures = new[] { new ShortcutGesture("Down") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ToggleMute,
            Category = "音量与音频",
            DisplayName = "静音切换",
            Description = "开启或关闭静音",
            DefaultGestures = new[] { new ShortcutGesture("M") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.CycleAudioTrack,
            Category = "音量与音频",
            DisplayName = "切换音轨",
            Description = "循环切换视频内置音频轨道",
            DefaultGestures = new[] { new ShortcutGesture("A") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.AudioDelayPlus,
            Category = "音量与音频",
            DisplayName = "音频提前 (+0.1秒)",
            Description = "增加音频延迟补偿 (+100ms)",
            DefaultGestures = new[] { new ShortcutGesture("CloseBracket", ShortcutModifiers.Shift) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.AudioDelayMinus,
            Category = "音量与音频",
            DisplayName = "音频延后 (-0.1秒)",
            Description = "减少音频延迟补偿 (-100ms)",
            DefaultGestures = new[] { new ShortcutGesture("OpenBracket", ShortcutModifiers.Shift) }
        });

        // 4. 倍速播放 (Playback Speed)
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SpeedUp,
            Category = "倍速播放",
            DisplayName = "加速播放 (+0.1x)",
            Description = "提升播放速度 (最高 4.0x)",
            DefaultGestures = new[] { new ShortcutGesture("C") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SpeedDown,
            Category = "倍速播放",
            DisplayName = "减速播放 (-0.1x)",
            Description = "降低播放速度 (最低 0.25x)",
            DefaultGestures = new[] { new ShortcutGesture("X") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ResetSpeed,
            Category = "倍速播放",
            DisplayName = "恢复正常倍速 (1.0x)",
            Description = "重置播放速度为标准 1.0x",
            DefaultGestures = new[] { new ShortcutGesture("Z") }
        });

        // 5. 画面与显示 (Video & Display)
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ToggleFullscreen,
            Category = "画面与显示",
            DisplayName = "全屏切换",
            Description = "进入或退出全屏模式",
            DefaultGestures = new[] { new ShortcutGesture("Enter"), new ShortcutGesture("F"), new ShortcutGesture("F11") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ToggleAlwaysOnTop,
            Category = "画面与显示",
            DisplayName = "窗口置顶切换",
            Description = "保持播放器窗口最前端显示",
            DefaultGestures = new[] { new ShortcutGesture("T") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.TakeScreenshot,
            Category = "画面与显示",
            DisplayName = "视频画面截图",
            Description = "捕捉并保存当前高清视频画面",
            DefaultGestures = new[] { new ShortcutGesture("S", ShortcutModifiers.Ctrl | ShortcutModifiers.Alt) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.Rotate90,
            Category = "画面与显示",
            DisplayName = "画面旋转 90°",
            Description = "顺时针循环旋转视频画面",
            DefaultGestures = new[] { new ShortcutGesture("R") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.FlipHorizontal,
            Category = "画面与显示",
            DisplayName = "水平镜像翻转",
            Description = "水平镜像反转视频画面",
            DefaultGestures = new[] { new ShortcutGesture("H") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.FlipVertical,
            Category = "画面与显示",
            DisplayName = "垂直翻转",
            Description = "垂直倒转视频画面",
            DefaultGestures = new[] { new ShortcutGesture("V") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.CycleAspectRatio,
            Category = "画面与显示",
            DisplayName = "画面比例切换",
            Description = "循环切换画面比例 (自动 / 16:9 / 4:3 / 铺满)",
            DefaultGestures = new[] { new ShortcutGesture("F6", ShortcutModifiers.Ctrl) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ToggleStats,
            Category = "画面与显示",
            DisplayName = "播放信息 / 性能统计",
            Description = "开启或关闭解码与帧率统计信息面板",
            DefaultGestures = new[] { new ShortcutGesture("I") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ToggleMaxQuality,
            Category = "画面与显示",
            DisplayName = "NVIDIA 极致画质 (RTX)",
            Description = "一键开启或关闭 RTX VSR 与高刷平滑极致画质",
            DefaultGestures = new[] { new ShortcutGesture("Q") }
        });

        // 6. 字幕控制 (Subtitle Control)
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.CycleSubtitleTrack,
            Category = "字幕控制",
            DisplayName = "切换字幕轨",
            Description = "循环选择内嵌或外挂字幕轨道",
            DefaultGestures = new[] { new ShortcutGesture("L") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ToggleSubtitleVisibility,
            Category = "字幕控制",
            DisplayName = "字幕显示 / 隐藏",
            Description = "显示或隐藏字幕",
            DefaultGestures = new[] { new ShortcutGesture("H", ShortcutModifiers.Alt) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.ToggleAiTranslation,
            Category = "字幕控制",
            DisplayName = "AI 实时字幕翻译",
            Description = "开启或关闭英文字幕实时翻译",
            DefaultGestures = new[] { new ShortcutGesture("T", ShortcutModifiers.Ctrl | ShortcutModifiers.Shift) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SubtitleDelayPlus,
            Category = "字幕控制",
            DisplayName = "字幕提前 (+0.1秒)",
            Description = "字幕时间提前 0.1 秒",
            DefaultGestures = new[] { new ShortcutGesture("CloseBracket") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SubtitleDelayMinus,
            Category = "字幕控制",
            DisplayName = "字幕延后 (-0.1秒)",
            Description = "字幕时间延后 0.1 秒",
            DefaultGestures = new[] { new ShortcutGesture("OpenBracket") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SubtitleSizeIncrease,
            Category = "字幕控制",
            DisplayName = "字幕字号放大",
            Description = "增大字幕字体大小",
            DefaultGestures = new[] { new ShortcutGesture("Plus", ShortcutModifiers.Ctrl) }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.SubtitleSizeDecrease,
            Category = "字幕控制",
            DisplayName = "字幕字号缩小",
            Description = "减小字幕字体大小",
            DefaultGestures = new[] { new ShortcutGesture("Minus", ShortcutModifiers.Ctrl) }
        });

        // 7. 导航与窗口 (Navigation & Window)
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.BackToLibrary,
            Category = "导航与窗口",
            DisplayName = "返回媒体库 / 退出全屏",
            Description = "退出当前全屏播放或返回媒体库列表",
            DefaultGestures = new[] { new ShortcutGesture("Escape") }
        });
        _definitions.Add(new ShortcutDefinition
        {
            Action = ShortcutAction.MinimizeWindow,
            Category = "导航与窗口",
            DisplayName = "最小化窗口",
            Description = "最小化播放器主窗口",
            DefaultGestures = new[] { new ShortcutGesture("M", ShortcutModifiers.Ctrl) }
        });
    }

    public void ResetToDefaults()
    {
        lock (_gate)
        {
            _activeShortcuts.Clear();
            foreach (var def in _definitions)
            {
                _activeShortcuts[def.Action] = new List<ShortcutGesture>(def.DefaultGestures);
            }
        }
        ShortcutsChanged?.Invoke();
    }

    public void LoadFromSettings(Dictionary<string, string>? customMap)
    {
        lock (_gate)
        {
            _activeShortcuts.Clear();
            foreach (var def in _definitions)
            {
                _activeShortcuts[def.Action] = new List<ShortcutGesture>(def.DefaultGestures);
            }

            if (customMap is not null)
            {
                foreach (var (actionStr, gestureStr) in customMap)
                {
                    if (Enum.TryParse<ShortcutAction>(actionStr, ignoreCase: true, out var action))
                    {
                        var gestures = gestureStr.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .Select(ShortcutGesture.Parse)
                            .ToList();
                        if (gestures.Count > 0)
                        {
                            _activeShortcuts[action] = gestures;
                        }
                    }
                }
            }
        }
        ShortcutsChanged?.Invoke();
    }

    public Dictionary<string, string> SaveToCustomMap()
    {
        var result = new Dictionary<string, string>();
        lock (_gate)
        {
            foreach (var def in _definitions)
            {
                if (_activeShortcuts.TryGetValue(def.Action, out var list))
                {
                    // Check if different from default
                    var isDefault = list.Count == def.DefaultGestures.Count &&
                                    list.Zip(def.DefaultGestures, (a, b) => a.Equals(b)).All(x => x);
                    if (!isDefault)
                    {
                        result[def.Action.ToString()] = string.Join(";", list.Select(g => g.ToString()));
                    }
                }
            }
        }
        return result;
    }

    public IReadOnlyList<ShortcutGesture> GetGestures(ShortcutAction action)
    {
        lock (_gate)
        {
            if (_activeShortcuts.TryGetValue(action, out var list))
                return list.ToList();
            var def = _definitions.FirstOrDefault(d => d.Action == action);
            return def?.DefaultGestures ?? Array.Empty<ShortcutGesture>();
        }
    }

    public string GetPrimaryGestureDisplay(ShortcutAction action)
    {
        var list = GetGestures(action);
        return list.Count > 0 ? list[0].ToString() : "无";
    }

    public string GetAllGesturesDisplay(ShortcutAction action)
    {
        var list = GetGestures(action);
        return list.Count > 0 ? string.Join(" / ", list.Select(g => g.ToString())) : "无";
    }

    public bool IsModifiedFromDefault(ShortcutAction action)
    {
        lock (_gate)
        {
            var def = _definitions.FirstOrDefault(d => d.Action == action);
            if (def is null) return false;
            if (!_activeShortcuts.TryGetValue(action, out var list)) return false;
            if (list.Count != def.DefaultGestures.Count) return true;
            return !list.Zip(def.DefaultGestures, (a, b) => a.Equals(b)).All(x => x);
        }
    }

    public void SetPrimaryGesture(ShortcutAction action, ShortcutGesture gesture)
    {
        lock (_gate)
        {
            if (gesture.IsEmpty)
            {
                _activeShortcuts[action] = new List<ShortcutGesture> { new ShortcutGesture("None") };
            }
            else
            {
                _activeShortcuts[action] = new List<ShortcutGesture> { gesture };
            }
        }
        ShortcutsChanged?.Invoke();
    }

    public void ResetAction(ShortcutAction action)
    {
        lock (_gate)
        {
            var def = _definitions.FirstOrDefault(d => d.Action == action);
            if (def is not null)
            {
                _activeShortcuts[action] = new List<ShortcutGesture>(def.DefaultGestures);
            }
        }
        ShortcutsChanged?.Invoke();
    }

    public ShortcutAction? FindConflictingAction(ShortcutGesture gesture, ShortcutAction? excludeAction = null)
    {
        if (gesture.IsEmpty) return null;
        lock (_gate)
        {
            foreach (var (act, list) in _activeShortcuts)
            {
                if (excludeAction.HasValue && act == excludeAction.Value) continue;
                if (list.Any(g => g.Equals(gesture)))
                    return act;
            }
        }
        return null;
    }

    public ShortcutAction? MatchAction(string key, bool ctrl, bool shift, bool alt)
    {
        var normKey = ShortcutGesture.NormalizeKeyName(key);
        if (normKey == "None") return null;

        var mods = ShortcutModifiers.None;
        if (ctrl) mods |= ShortcutModifiers.Ctrl;
        if (shift) mods |= ShortcutModifiers.Shift;
        if (alt) mods |= ShortcutModifiers.Alt;

        var test = new ShortcutGesture(normKey, mods);

        lock (_gate)
        {
            foreach (var (action, gestures) in _activeShortcuts)
            {
                if (gestures.Any(g => g.Equals(test)))
                    return action;
            }
        }

        return null;
    }
}
