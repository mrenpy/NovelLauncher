using System;
using System.Globalization;
using Avalonia.Data.Converters;
using NovelLauncher.Models;

namespace NovelLauncher.Converters;

/// <summary>DevStatus (InDevelopment/Finished/Abandoned) -> русский текст для UI.</summary>
public class DevStatusTextConverter : IValueConverter
{
    /// <summary>Enum -> русский текст. Общая точка: UI-конвертер и сортировка в VM.</summary>
    public static string ToText(DevStatus status) => status switch
    {
        DevStatus.InDevelopment => "В разработке",
        DevStatus.Finished => "Завершена",
        DevStatus.Abandoned => "Заброшена",
        _ => status.ToString()
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is DevStatus status ? ToText(status) : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => null;
}
