using Windows.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace QQPlayer.App.Services;

public sealed record ThemeSkinItem(
    string Id,
    string Name,
    string Category,
    string Description,
    bool IsLight,
    Color WindowBackground,
    Color NavPaneBackground,
    Color NavPaneBorder,
    Color CardBackground,
    Color CardHover,
    Color CardBorder,
    Color Accent,
    Color AccentHover,
    Color AccentLight,
    Color AccentSubtle,
    Color AccentSubtleBorder,
    Color OverlayBackground,
    Color TextPrimary,
    Color TextSecondary,
    Color TextTertiary,
    string AccentHex,
    string CardBgHex,
    string WindowBgHex)
{
    public SolidColorBrush WindowBgBrush => new(WindowBackground);
    public SolidColorBrush NavPaneBgBrush => new(NavPaneBackground);
    public SolidColorBrush AccentBrush => new(Accent);
    public SolidColorBrush CardBgBrush => new(CardBackground);
    public SolidColorBrush CardBorderBrush => new(CardBorder);
}

/// <summary>
/// Manages application-wide atmospheric color palettes and runtime theme switching.
/// 6 curated skins: 3 Light + 3 Vivid.
/// </summary>
public static class ThemeManager
{
    public static readonly IReadOnlyList<ThemeSkinItem> AvailableSkins = new List<ThemeSkinItem>
    {
        // ==================== 3 套明亮系列 (Bright & Light) ====================
        new("light_pure", "冰川雪白", "明亮系列", "冷调冰川灰银底色，纯白悬浮卡片与皇家宝蓝",
            true,
            Color.FromArgb(255, 232, 238, 245),       // Window: #E8EEF5
            Color.FromArgb(255, 221, 229, 240),       // NavPane: #DDE5F0
            Color.FromArgb(255, 203, 213, 225),       // NavBorder: #CBD5E1
            Color.FromArgb(255, 255, 255, 255),       // Card: #FFFFFF
            Color.FromArgb(255, 241, 245, 249),       // CardHover: #F1F5F9
            Color.FromArgb(255, 203, 213, 225),       // CardBorder: #CBD5E1
            Color.FromArgb(255, 37, 99, 235),         // Accent: #2563EB
            Color.FromArgb(255, 29, 78, 216),         // AccentHover: #1D4ED8
            Color.FromArgb(255, 59, 130, 246),        // AccentLight: #3B82F6
            Color.FromArgb(38, 37, 99, 235),          // AccentSubtle: #262563EB
            Color.FromArgb(89, 37, 99, 235),          // AccentSubtleBorder: #592563EB
            Color.FromArgb(242, 232, 238, 245),       // Overlay: #F2E8EEF5
            Color.FromArgb(255, 15, 23, 42),          // TextPrimary: #0F172A
            Color.FromArgb(255, 71, 85, 105),         // TextSecondary: #475569
            Color.FromArgb(255, 100, 116, 139),       // TextTertiary: #64748B
            "#2563EB", "#FFFFFF", "#E8EEF5"),

        new("light_warm", "暖杏奶咖", "明亮系列", "醇厚暖杏米黄底色，温润奶白卡片与焦糖暖金",
            true,
            Color.FromArgb(255, 245, 232, 211),       // Window: #F5E8D3
            Color.FromArgb(255, 235, 216, 190),       // NavPane: #EBD8BE
            Color.FromArgb(255, 217, 191, 157),       // NavBorder: #D9BF9D
            Color.FromArgb(255, 255, 253, 248),       // Card: #FFFDF8
            Color.FromArgb(255, 245, 236, 220),       // CardHover: #F5ECDC
            Color.FromArgb(255, 222, 192, 150),       // CardBorder: #DEC096
            Color.FromArgb(255, 217, 119, 6),         // Accent: #D97706
            Color.FromArgb(255, 180, 83, 9),          // AccentHover: #B45309
            Color.FromArgb(255, 245, 158, 11),        // AccentLight: #F59E0B
            Color.FromArgb(44, 217, 119, 6),          // AccentSubtle: #2CD97706
            Color.FromArgb(102, 217, 119, 6),         // AccentSubtleBorder: #66D97706
            Color.FromArgb(242, 245, 232, 211),       // Overlay: #F2F5E8D3
            Color.FromArgb(255, 56, 35, 20),          // TextPrimary: #382314
            Color.FromArgb(255, 120, 81, 48),         // TextSecondary: #785130
            Color.FromArgb(255, 163, 125, 87),        // TextTertiary: #A37D57
            "#D97706", "#FFFDF8", "#F5E8D3"),

        new("light_sky", "晴空蔚蓝", "明亮系列", "通透蔚蓝晴空底色，云朵白卡片与明亮天蓝",
            true,
            Color.FromArgb(255, 216, 238, 255),       // Window: #D8EEFF
            Color.FromArgb(255, 196, 228, 255),       // NavPane: #C4E4FF
            Color.FromArgb(255, 147, 197, 253),       // NavBorder: #93C5FD
            Color.FromArgb(255, 255, 255, 255),       // Card: #FFFFFF
            Color.FromArgb(255, 235, 245, 255),       // CardHover: #EBF5FF
            Color.FromArgb(255, 147, 197, 253),       // CardBorder: #93C5FD
            Color.FromArgb(255, 2, 132, 199),         // Accent: #0284C7
            Color.FromArgb(255, 3, 105, 161),         // AccentHover: #0369A1
            Color.FromArgb(255, 14, 165, 233),        // AccentLight: #0EA5E9
            Color.FromArgb(44, 2, 132, 199),          // AccentSubtle: #2C0284C7
            Color.FromArgb(102, 2, 132, 199),         // AccentSubtleBorder: #660284C7
            Color.FromArgb(242, 216, 238, 255),       // Overlay: #F2D8EEFF
            Color.FromArgb(255, 8, 47, 73),           // TextPrimary: #082F49
            Color.FromArgb(255, 3, 105, 161),         // TextSecondary: #0369A1
            Color.FromArgb(255, 56, 189, 248),        // TextTertiary: #38BDF8
            "#0284C7", "#FFFFFF", "#D8EEFF"),

        // ==================== 3 套鲜艳系列 (Vivid & Vibrant) ====================
        new("vivid_cyber", "赛博霓光", "鲜艳系列", "极具视觉张力的电竞霓光，高饱和洋红与电波幽紫",
            false,
            Color.FromArgb(255, 26, 10, 38),          // Window: #1A0A26
            Color.FromArgb(255, 38, 14, 56),          // NavPane: #260E38
            Color.FromArgb(255, 82, 26, 120),         // NavBorder: #521A78
            Color.FromArgb(255, 56, 20, 82),          // Card: #381452
            Color.FromArgb(255, 78, 27, 115),         // CardHover: #4E1B73
            Color.FromArgb(128, 255, 0, 127),         // CardBorder: #80FF007F
            Color.FromArgb(255, 255, 0, 127),         // Accent: #FF007F
            Color.FromArgb(255, 225, 29, 72),         // AccentHover: #E11D48
            Color.FromArgb(255, 255, 77, 148),        // AccentLight: #FF4D94
            Color.FromArgb(64, 255, 0, 127),          // AccentSubtle: #40FF007F
            Color.FromArgb(128, 255, 0, 127),         // AccentSubtleBorder: #80FF007F
            Color.FromArgb(230, 26, 10, 38),          // Overlay: #E61A0A26
            Color.FromArgb(255, 255, 241, 242),       // TextPrimary: #FFF1F2
            Color.FromArgb(255, 254, 205, 211),       // TextSecondary: #FECDD3
            Color.FromArgb(255, 244, 114, 182),       // TextTertiary: #F472B6
            "#FF007F", "#381452", "#1A0A26"),

        new("vivid_azure", "蔚蓝深海", "鲜艳系列", "浓郁高饱和皇家深海蓝，耀眼荧光天蓝与深海幻影",
            false,
            Color.FromArgb(255, 6, 24, 54),           // Window: #061836
            Color.FromArgb(255, 9, 34, 77),           // NavPane: #09224D
            Color.FromArgb(255, 19, 68, 153),         // NavBorder: #134499
            Color.FromArgb(255, 13, 48, 107),         // Card: #0D306B
            Color.FromArgb(255, 18, 63, 140),         // CardHover: #123F8C
            Color.FromArgb(128, 0, 210, 255),         // CardBorder: #8000D2FF
            Color.FromArgb(255, 0, 210, 255),         // Accent: #00D2FF
            Color.FromArgb(255, 2, 132, 199),         // AccentHover: #0284C7
            Color.FromArgb(255, 56, 189, 248),        // AccentLight: #38BDF8
            Color.FromArgb(64, 0, 210, 255),          // AccentSubtle: #4000D2FF
            Color.FromArgb(128, 0, 210, 255),         // AccentSubtleBorder: #8000D2FF
            Color.FromArgb(230, 6, 24, 54),           // Overlay: #E6061836
            Color.FromArgb(255, 240, 249, 255),       // TextPrimary: #F0F9FF
            Color.FromArgb(255, 186, 230, 253),       // TextSecondary: #BAE6FD
            Color.FromArgb(255, 56, 189, 248),        // TextTertiary: #38BDF8
            "#00D2FF", "#0D306B", "#061836"),

        new("vivid_sunset", "赤霞落日", "鲜艳系列", "热烈奔放的落日晚霞，火烈珊瑚橙与深邃红酒酒红",
            false,
            Color.FromArgb(255, 38, 11, 18),          // Window: #260B12
            Color.FromArgb(255, 54, 16, 26),          // NavPane: #36101A
            Color.FromArgb(255, 102, 30, 48),         // NavBorder: #661E30
            Color.FromArgb(255, 74, 21, 35),          // Card: #4A1523
            Color.FromArgb(255, 97, 28, 46),          // CardHover: #611C2E
            Color.FromArgb(128, 255, 87, 34),         // CardBorder: #80FF5722
            Color.FromArgb(255, 255, 87, 34),         // Accent: #FF5722
            Color.FromArgb(255, 230, 74, 25),         // AccentHover: #E64A19
            Color.FromArgb(255, 255, 138, 101),       // AccentLight: #FF8A65
            Color.FromArgb(64, 255, 87, 34),          // AccentSubtle: #40FF5722
            Color.FromArgb(128, 255, 87, 34),         // AccentSubtleBorder: #80FF5722
            Color.FromArgb(230, 38, 11, 18),          // Overlay: #E6260B12
            Color.FromArgb(255, 255, 247, 237),       // TextPrimary: #FFF7ED
            Color.FromArgb(255, 254, 215, 170),       // TextSecondary: #FED7AA
            Color.FromArgb(255, 251, 146, 60),        // TextTertiary: #FB923C
            "#FF5722", "#4A1523", "#260B12"),
    };

    public static ThemeSkinItem CurrentSkin { get; private set; } = AvailableSkins[0];
    public static string CurrentSkinId => CurrentSkin.Id;
    public static event EventHandler? SkinChanged;

    public static void ApplySkin(string? skinId)
    {
        var skin = AvailableSkins.FirstOrDefault(s => s.Id.Equals(skinId, StringComparison.OrdinalIgnoreCase))
                   ?? AvailableSkins[0];

        CurrentSkin = skin;

        if (Application.Current?.Resources is not ResourceDictionary res) return;

        // Accent Tints
        res["AccentColor"] = skin.Accent;
        SetOrUpdateBrush(res, "AccentBrush", skin.Accent);
        SetOrUpdateBrush(res, "AccentHoverBrush", skin.AccentHover);
        SetOrUpdateBrush(res, "AccentLightBrush", skin.AccentLight);
        SetOrUpdateBrush(res, "AccentSubtleBrush", skin.AccentSubtle);
        SetOrUpdateBrush(res, "AccentSubtleBorderBrush", skin.AccentSubtleBorder);

        // Whole App Backgrounds & Panes
        SetOrUpdateBrush(res, "WindowBackgroundBrush", skin.WindowBackground);
        SetOrUpdateBrush(res, "NavPaneBackgroundBrush", skin.NavPaneBackground);
        SetOrUpdateBrush(res, "NavPaneBorderBrush", skin.NavPaneBorder);
        SetOrUpdateBrush(res, "TitleBarBackgroundBrush", skin.WindowBackground);

        // Card Surfaces & Overlays
        SetOrUpdateBrush(res, "CardBackgroundBrush", skin.CardBackground);
        SetOrUpdateBrush(res, "CardHoverBrush", skin.CardHover);
        SetOrUpdateBrush(res, "CardBorderBrush", skin.CardBorder);
        SetOrUpdateBrush(res, "OverlayBackgroundBrush", skin.OverlayBackground);

        // Typography
        SetOrUpdateBrush(res, "TextPrimaryBrush", skin.TextPrimary);
        SetOrUpdateBrush(res, "TextSecondaryBrush", skin.TextSecondary);
        SetOrUpdateBrush(res, "TextTertiaryBrush", skin.TextTertiary);

        SkinChanged?.Invoke(null, EventArgs.Empty);
    }

    private static void SetOrUpdateBrush(ResourceDictionary res, string key, Color color)
    {
        if (res.TryGetValue(key, out var existing) && existing is SolidColorBrush brush)
        {
            brush.Color = color;
        }
        else
        {
            res[key] = new SolidColorBrush(color);
        }
    }
}
