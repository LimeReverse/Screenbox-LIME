using System;
using Screenbox.Strings;
using Windows.UI.Xaml.Data;

namespace Screenbox.Converters;

/// <summary>
/// Formats player on-screen controls hide delay values in seconds, rendering <c>0</c> as <c>"Immediate"</c>.
/// </summary>
public sealed partial class ControlsHideDelayConverter : IValueConverter
{
    /// <summary>
    /// Converts a controls hide delay value in seconds to its display label.
    /// </summary>
    /// <param name="seconds">The delay in seconds; values less than or equal to <c>0</c> return <c>"Immediate"</c>.</param>
    /// <returns>The localized seconds label or <c>"Immediate"</c>.</returns>
    public static string ToDisplayString(int seconds)
    {
        return seconds <= 0 ? "Immediate" : Resources.SecondsCount(seconds);
    }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return value is int seconds ? ToDisplayString(seconds) : string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}
