using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using NovelLauncher.Models;

namespace NovelLauncher.Converters;

/// <summary>
/// Заливка точки-оценки: SelectedRating == ConverterParameter → сплошной
/// цвет точки, иначе прозрачная (остаётся только цветной контур).
/// </summary>
public sealed class RatingDotFillConverter : IValueConverter
{
    private static readonly SolidColorBrush Good = new(Color.Parse("#5E9E2F"));
    // Янтарный — общий «нейтральный» цвет данных (как Играю / В разработке в статистике).
    private static readonly SolidColorBrush Neutral = new(Color.Parse("#E0A33A"));
    private static readonly SolidColorBrush Bad = new(Color.Parse("#A33B3B"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not UserRating rating
            || !Enum.TryParse<UserRating>(parameter as string, out var target))
            return Brushes.Transparent;

        var brush = target switch
        {
            UserRating.Good => Good,
            UserRating.Neutral => Neutral,
            UserRating.Bad => Bad,
            _ => null
        };
        return brush is not null && rating == target ? brush : Brushes.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
