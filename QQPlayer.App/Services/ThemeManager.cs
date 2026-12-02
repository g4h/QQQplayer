using Windows.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

        // ==================== 1 套鲜艳浓郁系列 (Vivid & Vibrant) ====================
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

        // Control Interactive States (Ensuring readable text on hover/pressed)
        SetOrUpdateBrush(res, "ButtonForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "ButtonForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "ButtonForegroundPressed", skin.TextPrimary);
        SetOrUpdateBrush(res, "ButtonForegroundDisabled", skin.TextTertiary);

        SetOrUpdateBrush(res, "NavigationViewItemForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "NavigationViewItemForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "NavigationViewItemForegroundPressed", skin.TextPrimary);
        SetOrUpdateBrush(res, "NavigationViewItemForegroundSelected", skin.Accent);
        SetOrUpdateBrush(res, "NavigationViewItemForegroundSelectedPointerOver", skin.AccentLight);

        SetOrUpdateBrush(res, "ToggleButtonForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "ToggleButtonForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "ToggleButtonForegroundPressed", skin.TextPrimary);

        SetOrUpdateBrush(res, "HyperlinkButtonForeground", skin.Accent);
        SetOrUpdateBrush(res, "HyperlinkButtonForegroundPointerOver", skin.AccentLight);

        SetOrUpdateBrush(res, "ListViewItemForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "ListViewItemForegroundPointerOver", skin.TextPrimary);

        SetOrUpdateBrush(res, "MenuFlyoutPresenterBackground", skin.CardBackground);
        SetOrUpdateBrush(res, "MenuFlyoutPresenterBorderBrush", skin.CardBorder);
        SetOrUpdateBrush(res, "MenuFlyoutItemForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "MenuFlyoutItemForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "MenuFlyoutItemForegroundPressed", skin.TextPrimary);
        SetOrUpdateBrush(res, "MenuFlyoutItemForegroundDisabled", skin.TextTertiary);
        SetOrUpdateBrush(res, "MenuFlyoutSubItemForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "MenuFlyoutSubItemForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "ToggleMenuFlyoutItemForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "ToggleMenuFlyoutItemForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "MenuFlyoutSeparatorBackground", skin.CardBorder);

        SetOrUpdateBrush(res, "ContentDialogBackground", skin.CardBackground);
        SetOrUpdateBrush(res, "ContentDialogForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "ContentDialogBorderBrush", skin.CardBorder);
        SetOrUpdateBrush(res, "ContentDialogSmokeFill", skin.OverlayBackground);
        SetOrUpdateBrush(res, "ContentDialogTopOverlayBackground", skin.CardBackground);

        SetOrUpdateBrush(res, "ComboBoxForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "ComboBoxForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "ComboBoxForegroundPressed", skin.TextPrimary);
        SetOrUpdateBrush(res, "ComboBoxForegroundDisabled", skin.TextTertiary);
        SetOrUpdateBrush(res, "ComboBoxBackground", skin.CardBackground);
        SetOrUpdateBrush(res, "ComboBoxBackgroundPointerOver", skin.CardHover);
        SetOrUpdateBrush(res, "ComboBoxBorderBrush", skin.CardBorder);
        SetOrUpdateBrush(res, "ComboBoxPlaceHolderForeground", skin.TextSecondary);
        SetOrUpdateBrush(res, "ComboBoxDropDownBackground", skin.CardBackground);

        SetOrUpdateBrush(res, "TextControlForeground", skin.TextPrimary);
        SetOrUpdateBrush(res, "TextControlForegroundPointerOver", skin.TextPrimary);
        SetOrUpdateBrush(res, "TextControlForegroundFocused", skin.TextPrimary);
        SetOrUpdateBrush(res, "TextControlForegroundDisabled", skin.TextTertiary);
        SetOrUpdateBrush(res, "TextControlBackground", skin.CardBackground);
        SetOrUpdateBrush(res, "TextControlBackgroundPointerOver", skin.CardHover);
        SetOrUpdateBrush(res, "TextControlBackgroundFocused", skin.CardBackground);
        SetOrUpdateBrush(res, "TextControlBorderBrush", skin.CardBorder);
        SetOrUpdateBrush(res, "TextControlBorderBrushPointerOver", skin.Accent);
        SetOrUpdateBrush(res, "TextControlBorderBrushFocused", skin.Accent);
        SetOrUpdateBrush(res, "TextControlPlaceholderForeground", skin.TextSecondary);
        SetOrUpdateBrush(res, "TextControlPlaceholderForegroundPointerOver", skin.TextSecondary);
        SetOrUpdateBrush(res, "TextControlPlaceholderForegroundFocused", skin.TextTertiary);

        SkinChanged?.Invoke(null, EventArgs.Empty);
    }

    public static ElementTheme DialogTheme => CurrentSkin.IsLight ? ElementTheme.Light : ElementTheme.Dark;

    public static Brush GetBrush(string key, Color fallback)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Brush brush)
            return brush;
        return new SolidColorBrush(fallback);
    }

    /// <summary>Aligns a dialog with the current skin so text stays readable on the dialog surface.</summary>
    public static void ApplyToDialog(ContentDialog dialog)
    {
        dialog.RequestedTheme = DialogTheme;
        dialog.Background = GetBrush("CardBackgroundBrush", CurrentSkin.CardBackground);
        dialog.Foreground = GetBrush("TextPrimaryBrush", CurrentSkin.TextPrimary);
        dialog.BorderBrush = GetBrush("CardBorderBrush", CurrentSkin.CardBorder);
    }

    public static TextBlock CreateDialogText(string text, bool secondary = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = secondary ? 12 : 14,
        Foreground = GetBrush(
            secondary ? "TextSecondaryBrush" : "TextPrimaryBrush",
            secondary ? CurrentSkin.TextSecondary : CurrentSkin.TextPrimary)
    };

    public static FontFamily SymbolFontFamily
    {
        get
        {
            try
            {
                if (Application.Current?.Resources is { } res
                    && res.TryGetValue("SymbolThemeFontFamily", out var value))
                {
                    if (value is FontFamily ff) return ff;
                    if (value is string s && !string.IsNullOrWhiteSpace(s)) return new FontFamily(s);
                }
            }
            catch { }
            return new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        }
    }

    public static ComboBox CreateDialogComboBox()
    {
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 280,
            RequestedTheme = DialogTheme,
            Foreground = GetBrush("TextPrimaryBrush", CurrentSkin.TextPrimary),
            Background = GetBrush("CardBackgroundBrush", CurrentSkin.CardBackground),
            BorderBrush = GetBrush("CardBorderBrush", CurrentSkin.CardBorder)
        };
        return combo;
    }

    private static void SetOrUpdateBrush(ResourceDictionary res, string key, Color color)
    {
        try
        {
            if (res.TryGetValue(key, out var existing) && existing is SolidColorBrush brush)
            {
                try
                {
                    brush.Color = color;
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    // Read-only / system brush from XamlControlsResources: replace in dictionary instead of mutating
                }
            }
            res[key] = new SolidColorBrush(color);
        }
        catch
        {
            // Suppress any other COM/WinRT dictionary lock errors
        }
    }
}
