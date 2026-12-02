using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace NovelLauncher.Converters;

/// <summary>
/// true, если значение привязки равно ConverterParameter.
/// ConvertBack: checked -> параметр, unchecked -> ничего (для групп RadioButton).
/// </summary>
public class EqualityConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Equals(value, parameter);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? parameter : BindingOperations.DoNothing;
}
