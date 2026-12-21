using System.Windows;

namespace Island.App.Animations;

/// <summary>
/// Single source of the effective "reduce motion" preference: the app's toggle OR the Windows
/// "Show animations in Windows" switch (<see cref="SystemParameters.ClientAreaAnimation"/>).
/// </summary>
public static class MotionPreferences
{
    /// <summary>True when animations should be reduced: the app setting or the Windows animation switch is off.</summary>
    public static bool EffectiveReduceMotion(bool appSetting) =>
        appSetting || !SystemParameters.ClientAreaAnimation;

    /// <summary>True when a <see cref="SystemParameters.StaticPropertyChanged"/> notification may change motion.</summary>
    public static bool IsMotionParameter(string? propertyName) =>
        string.IsNullOrEmpty(propertyName) || propertyName == nameof(SystemParameters.ClientAreaAnimation);
}
