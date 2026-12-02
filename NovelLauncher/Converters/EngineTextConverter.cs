using System;
using System.Globalization;
using Avalonia.Data.Converters;
using NovelLauncher.Models;

namespace NovelLauncher.Converters;

/// <summary>
/// Подпись движка — одна для всех окон (главное, редактор, статистика).
/// RenPy_SDK и RenPy_Bundled сливаем в «Ren'Py»; способ запуска различаем
/// только в редакторе (ConverterParameter=editor), где его и выбирают.
/// </summary>
public sealed class EngineTextConverter : IValueConverter
{
    public static string ToText(EngineType engine) => engine switch
    {
        EngineType.RenPy_SDK or EngineType.RenPy_Bundled => "Ren'Py",
        EngineType.RPGM => "RPG Maker",
        EngineType.Other => "Другой",
        _ => engine.ToString()
    };

    /// <summary>Подпись в выпадающем списке редактора: оба Ren'Py должны различаться.</summary>
    public static string ToEditorText(EngineType engine) => engine switch
    {
        EngineType.RenPy_SDK => "Ren'Py (SDK)",
        EngineType.RenPy_Bundled => "Ren'Py (.exe)",
        _ => ToText(engine)
    };

    /// <summary>Канонический ключ для статистики/группировки — сливает оба RenPy в один.</summary>
    public static EngineType Normalize(EngineType engine) =>
        engine is EngineType.RenPy_SDK or EngineType.RenPy_Bundled
            ? EngineType.RenPy_SDK
            : engine;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is EngineType e
            ? (parameter as string == "editor" ? ToEditorText(e) : ToText(e))
            : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
