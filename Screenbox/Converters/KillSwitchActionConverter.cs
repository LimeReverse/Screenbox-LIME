using System;
using Screenbox.Core.Enums;
using Windows.UI.Xaml.Data;

namespace Screenbox.Converters;

/// <summary>
/// Formats <see cref="KillSwitchAction"/> values for display in settings.
/// </summary>
public sealed partial class KillSwitchActionConverter : IValueConverter
{
    /// <summary>
    /// Converts a <see cref="KillSwitchAction"/> value to its display label.
    /// </summary>
    /// <param name="action">The kill switch action.</param>
    /// <returns>The human-readable action label.</returns>
    public static string ToDisplayString(KillSwitchAction action)
    {
        return action switch
        {
            KillSwitchAction.StopAndHide => "Stop & hide (minimize)",
            KillSwitchAction.CloseApp => "Close LimeBox",
            _ => action.ToString()
        };
    }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return value is KillSwitchAction action ? ToDisplayString(action) : string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}
