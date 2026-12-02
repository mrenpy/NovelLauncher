using System;
using System.Globalization;
using Avalonia.Data.Converters;
using NovelLauncher.Models;

namespace NovelLauncher.Converters;

/// <summary>GameStatus (NotStarted/Playing/...) -> русский текст для UI.</summary>
public class GameStatusTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is GameStatus status
            ? status switch
            {
                GameStatus.NotStarted => "Не начато",
                GameStatus.Playing => "Играю",
                GameStatus.Completed => "Пройдено",
                GameStatus.Dropped => "Брошено",
                _ => status.ToString()
            }
            : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => null;
}
