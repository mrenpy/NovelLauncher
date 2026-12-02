using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace NovelLauncher.Converters;

/// <summary>PlayTimeSeconds -> "X ч Y мин".</summary>
public class PlayTimeConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not int seconds || seconds <= 0) return "0 мин";

        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours} ч {t.Minutes} мин"
            : $"{t.Minutes} мин";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => null;
}
