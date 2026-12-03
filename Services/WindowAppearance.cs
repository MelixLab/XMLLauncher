using Windows.UI.ViewManagement;

namespace LinxLauncher.Services;

internal static class WindowAppearance
{
    private static readonly UISettings SystemUi = new();
    private static readonly AccessibilitySettings Accessibility = new();

    internal static bool HighContrast => Accessibility.HighContrast;
    internal static double MotionAmount
    {
        get
        {
            var settings = AppState.Settings;
            if (!SystemUi.AnimationsEnabled || HighContrast || settings.AnimationLevel == 0) return 0;
            return Math.Clamp(settings.AnimationStrength, 0, 100) / 100d * (settings.AnimationLevel == 1 ? .35 : 1);
        }
    }
    internal static bool NavigateWithMotion => AppState.Settings.AnimationLevel >= 2 && MotionAmount > 0;
    internal static double Density => AppState.Settings.LayoutDensity switch { -1 => .75, 1 => 1.25, _ => 1 };
    internal static double Radius => Math.Clamp(AppState.Settings.GlobalCornerRadius, 0, 24);
}
