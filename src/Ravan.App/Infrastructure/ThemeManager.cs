using System.Windows;
using System.Windows.Media;

namespace Ravan.App.Infrastructure;

/// <summary>
/// Classic Noir &amp; 18K Royal Gold Design Token Manager (Dark Luxury Noir &amp; Classic Warm Ivory Light).
/// </summary>
public static class ThemeManager
{
    public static void ApplyTheme(ResourceDictionary resources, bool isDark, bool compactMode = false)
    {
        ArgumentNullException.ThrowIfNull(resources);
        EmbeddedFontBootstrapper.EnsureInitialized(resources);

        static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

        static SolidColorBrush Frozen(string hex)
        {
            var brush = new SolidColorBrush(Parse(hex));
            brush.Freeze();
            return brush;
        }

        static LinearGradientBrush FrozenGrad3(string hex1, string hex2, string hex3, double angle = 135)
        {
            var grad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = angle == 90 ? new Point(0, 1) : new Point(1, 1)
            };
            grad.GradientStops.Add(new GradientStop(Parse(hex1), 0.0));
            grad.GradientStops.Add(new GradientStop(Parse(hex2), 0.55));
            grad.GradientStops.Add(new GradientStop(Parse(hex3), 1.0));
            grad.Freeze();
            return grad;
        }

        if (isDark)
        {
            // Classic Matte Black & 18K Royal Gold
            resources["BgPrimaryBrush"] = Frozen("#080706");
            resources["BgSecondaryBrush"] = Frozen("#0E0D0B");
            resources["CardSurfaceBrush"] = Frozen("#13110E");
            resources["HoverSurfaceBrush"] = Frozen("#1D1912");
            resources["AccentPrimaryBrush"] = Frozen("#D4AF37");
            resources["AccentSecondaryBrush"] = Frozen("#F0D57B");
            resources["SuccessBrush"] = Frozen("#D4AF37");
            resources["WarningBrush"] = Frozen("#E6B84C");
            resources["CriticalBrush"] = Frozen("#C94A4A");
            resources["TextPrimaryBrush"] = Frozen("#F5EFE2");
            resources["TextSecondaryBrush"] = Frozen("#9E937E");
            resources["BorderDefaultBrush"] = Frozen("#2C2518");

            resources["BgBrush"] = resources["BgPrimaryBrush"];
            resources["WindowCanvasBrush"] = FrozenGrad3("#0B0A08", "#070605", "#040403", 90);
            resources["TitleBarBrush"] = Frozen("#0B0A08");
            resources["SidebarBrush"] = Frozen("#0E0D0B");
            resources["CardBrush"] = Frozen("#13110E");
            resources["CardElevatedBrush"] = Frozen("#1B1812");
            resources["BentoCardBrush"] = Frozen("#13110E");
            resources["SurfaceSubtleBrush"] = Frozen("#0E0D0B");
            resources["GaugeTrackBrush"] = Frozen("#231E14");
            resources["BorderSubtleBrush"] = Frozen("#2C2518");
            resources["BorderGlowBrush"] = Frozen("#D4AF37");

            resources["AccentBrush"] = Frozen("#D4AF37");
            resources["AccentHoverBrush"] = Frozen("#E6C65A");
            resources["AccentGradientBrush"] = FrozenGrad3("#EAD07A", "#C59B27", "#9E7918");
            resources["AccentHoverGradientBrush"] = FrozenGrad3("#F6DF8E", "#D4AF37", "#B38B20");
            resources["HeroBorderBrush"] = FrozenGrad3("#EAD07A", "#B89028", "#6B5014");
            resources["AccentCyanBrush"] = Frozen("#D4AF37");
            resources["AccentVioletBrush"] = Frozen("#E8CB72");

            resources["SuccessSubtleBrush"] = Frozen("#1E190D");
            resources["WarningSubtleBrush"] = Frozen("#241C0B");
            resources["DangerTextBrush"] = Frozen("#D96B6B");
            resources["DangerBorderBrush"] = Frozen("#6E2D2D");
            resources["DangerBgBrush"] = Frozen("#1F0E0E");

            resources["SecondaryBtnBgBrush"] = Frozen("#161410");
            resources["SecondaryBtnHoverBrush"] = Frozen("#221D14");
            resources["GridRowBrush"] = Frozen("#0E0D0B");
            resources["GridAltRowBrush"] = Frozen("#13110E");
            resources["GridHoverBrush"] = Frozen("#1F1A12");
            resources["InputBgBrush"] = Frozen("#0A0907");
            resources["ScrollThumbBrush"] = Frozen("#332B1A");
            resources["ScrollThumbHoverBrush"] = Frozen("#594927");
            resources["ToggleOffTrackBrush"] = Frozen("#241F15");
            resources["ModalOverlayBrush"] = Frozen("#CC050403");
            resources["SkeletonBrush"] = Frozen("#1D1912");

            resources["CpuLineBrush"] = Frozen("#D4AF37");
            resources["CpuFillBrush"] = Frozen("#26D4AF37");
            resources["RamLineBrush"] = Frozen("#F0D57B");
            resources["RamFillBrush"] = Frozen("#22F0D57B");
            resources["CommitLineBrush"] = Frozen("#9E7B28");

            resources[SystemColors.WindowBrushKey] = Frozen("#13110E");
            resources[SystemColors.WindowTextBrushKey] = Frozen("#F5EFE2");
            resources[SystemColors.ControlBrushKey] = Frozen("#161410");
            resources[SystemColors.ControlTextBrushKey] = Frozen("#F5EFE2");
            resources[SystemColors.HighlightBrushKey] = Frozen("#9E7918");
            resources[SystemColors.HighlightTextBrushKey] = Frozen("#080706");
        }
        else
        {
            // Classic Warm Ivory & Antique Royal Gold Light Mode
            resources["BgPrimaryBrush"] = Frozen("#F7F3EA");
            resources["BgSecondaryBrush"] = Frozen("#EFE9DC");
            resources["CardSurfaceBrush"] = Frozen("#FCF9F2");
            resources["HoverSurfaceBrush"] = Frozen("#EFE6D2");
            resources["AccentPrimaryBrush"] = Frozen("#8F6B14");
            resources["AccentSecondaryBrush"] = Frozen("#B3871C");
            resources["SuccessBrush"] = Frozen("#8F6B14");
            resources["WarningBrush"] = Frozen("#B47814");
            resources["CriticalBrush"] = Frozen("#B83B3B");
            resources["TextPrimaryBrush"] = Frozen("#1A1610");
            resources["TextSecondaryBrush"] = Frozen("#5E5443");
            resources["BorderDefaultBrush"] = Frozen("#D6C9AE");

            resources["BgBrush"] = resources["BgPrimaryBrush"];
            resources["WindowCanvasBrush"] = Frozen("#F7F3EA");
            resources["TitleBarBrush"] = Frozen("#EFE9DC");
            resources["SidebarBrush"] = Frozen("#EFE9DC");
            resources["CardBrush"] = Frozen("#FCF9F2");
            resources["CardElevatedBrush"] = Frozen("#FFFFFF");
            resources["BentoCardBrush"] = Frozen("#FCF9F2");
            resources["SurfaceSubtleBrush"] = Frozen("#F2ECE0");
            resources["GaugeTrackBrush"] = Frozen("#E3D9C3");
            resources["BorderSubtleBrush"] = Frozen("#D6C9AE");
            resources["BorderGlowBrush"] = Frozen("#8F6B14");

            resources["AccentBrush"] = Frozen("#8F6B14");
            resources["AccentHoverBrush"] = Frozen("#75560E");
            resources["AccentGradientBrush"] = FrozenGrad3("#B3871C", "#8F6B14", "#6E510C");
            resources["AccentHoverGradientBrush"] = FrozenGrad3("#C89B28", "#9E7718", "#78580D");
            resources["HeroBorderBrush"] = FrozenGrad3("#B3871C", "#8F6B14", "#6E510C");
            resources["AccentCyanBrush"] = Frozen("#8F6B14");
            resources["AccentVioletBrush"] = Frozen("#B3871C");

            resources["SuccessSubtleBrush"] = Frozen("#F3EAD4");
            resources["WarningSubtleBrush"] = Frozen("#F7EBD2");
            resources["DangerTextBrush"] = Frozen("#B83B3B");
            resources["DangerBorderBrush"] = Frozen("#D99B9B");
            resources["DangerBgBrush"] = Frozen("#FCEAEA");

            resources["SecondaryBtnBgBrush"] = Frozen("#EFE9DC");
            resources["SecondaryBtnHoverBrush"] = Frozen("#E4DAC5");
            resources["GridRowBrush"] = Frozen("#FCF9F2");
            resources["GridAltRowBrush"] = Frozen("#F5EFE3");
            resources["GridHoverBrush"] = Frozen("#EFE6D2");
            resources["InputBgBrush"] = Frozen("#FFFFFF");
            resources["ScrollThumbBrush"] = Frozen("#C9BA9B");
            resources["ScrollThumbHoverBrush"] = Frozen("#A89672");
            resources["ToggleOffTrackBrush"] = Frozen("#D6C9AE");
            resources["ModalOverlayBrush"] = Frozen("#801A1610");
            resources["SkeletonBrush"] = Frozen("#E6DEC8");

            resources["CpuLineBrush"] = Frozen("#8F6B14");
            resources["CpuFillBrush"] = Frozen("#248F6B14");
            resources["RamLineBrush"] = Frozen("#B3871C");
            resources["RamFillBrush"] = Frozen("#20B3871C");
            resources["CommitLineBrush"] = Frozen("#6E510C");

            resources[SystemColors.WindowBrushKey] = Frozen("#FCF9F2");
            resources[SystemColors.WindowTextBrushKey] = Frozen("#1A1610");
            resources[SystemColors.ControlBrushKey] = Frozen("#EFE9DC");
            resources[SystemColors.ControlTextBrushKey] = Frozen("#1A1610");
            resources[SystemColors.HighlightBrushKey] = Frozen("#8F6B14");
            resources[SystemColors.HighlightTextBrushKey] = Frozen("#FFFFFF");
        }

        // Density Tokens
        resources["CardPaddingThickness"] = compactMode ? new Thickness(10) : new Thickness(15);
        resources["PageMarginThickness"] = compactMode ? new Thickness(14, 10, 14, 10) : new Thickness(22, 16, 22, 16);
        resources["DataGridRowHeight"] = compactMode ? 31.0 : 38.0;
    }
}
