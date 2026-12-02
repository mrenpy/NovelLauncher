using System;
using System.Globalization;
using Avalonia.Data.Converters;
using NovelLauncher.Models;

namespace NovelLauncher.Converters;

/// <summary>
/// Отображение движка: RenPy_SDK и RenPy_Bundled сливаем в «RenPy» —
/// приписка нужна только в редакторе для выбора способа запуска.
/// </summary>
public sealed class EngineTextConverter : IValueConverter
{
    public static string ToText(EngineType engine) => engine switch
    {
        EngineType.RenPy_SDK or EngineType.RenPy_Bundled => "RenPy",
        _ => engine.ToString()
    };

    /// <summary>Канонический ключ для статистики/группировки — сливает оба RenPy в один.</summary>
    public static EngineType Normalize(EngineType engine) =>
        engine is EngineType.RenPy_SDK or EngineType.RenPy_Bundled
            ? EngineType.RenPy_SDK
            : engine;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is EngineType e ? ToText(e) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
