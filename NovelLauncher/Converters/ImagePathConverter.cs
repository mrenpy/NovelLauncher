using System;
using System.Globalization;
using System.IO;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using NovelLauncher.Helpers;

namespace NovelLauncher.Converters;

/// <summary>
/// Имя файла из БД (cover_123.jpg) -> миниатюра из папки Images.
/// Абсолютные пути тоже принимает (на случай старых записей и превью в редакторе).
///
/// ConverterParameter — размер рамки показа в DIP разметки: "32x32", "Logo:99x110".
/// Картинка декодируется под эту рамку с учётом текущего масштаба экрана
/// (ThumbnailCache.DisplayScale: DPI × Viewbox), а не в исходном разрешении,
/// и кладётся в ThumbnailCache.Ui с лимитом по памяти.
/// Префикс "Logo" — при отсутствии картинки вернуть иконку лаунчера.
///
/// Только для небольших картинок: фон главного окна и скриншоты
/// грузятся во ViewModel асинхронно.
/// </summary>
public class ImagePathConverter : IValueConverter
{
    /// <summary>Рамка по умолчанию, если параметр не задан.</summary>
    private const int DefaultBox = 256;

    /// <summary>Иконка лаунчера — фолбэк для игр без своей обложки (параметр с "Logo").</summary>
    private static readonly Lazy<Bitmap?> LogoBitmap = new(LoadLogoBitmap);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        ParseParameter(parameter as string, out var useLogo, out var boxW, out var boxH);

        if (value is string path && !string.IsNullOrWhiteSpace(path))
        {
            var fullPath = Path.IsPathFullyQualified(path)
                ? path
                : Path.Combine(PathHelper.ImagesDirectory, path);

            if (File.Exists(fullPath))
            {
                try
                {
                    var bitmap = ThumbnailCache.Ui.GetOrLoad(fullPath, boxW, boxH);
                    if (bitmap is not null) return bitmap;
                }
                catch
                {
                    // Упали на загрузке — отдаём фолбэк, если просили.
                }
            }
        }

        return useLogo ? LogoBitmap.Value : null;
    }

    /// <summary>
    /// "Logo:32x32" -> useLogo=true и рамка 32×32 DIP в пикселях при текущем масштабе.
    /// Пустой/"Logo" -> рамка по умолчанию.
    /// </summary>
    private static void ParseParameter(string? parameter, out bool useLogo, out int boxW, out int boxH)
    {
        var p = parameter ?? string.Empty;
        useLogo = p.StartsWith("Logo", StringComparison.Ordinal);
        if (useLogo)
            p = p.Length > 4 && p[4] == ':' ? p[5..] : string.Empty;

        boxW = boxH = DefaultBox;
        var parts = p.Split('x', StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
            && w > 0 && h > 0)
        {
            (boxW, boxH) = ThumbnailCache.PixelBox(w, h);
        }
    }

    /// <summary>Достаёт встроенный Assets\logo.ico (иконка лаунчера) и декодирует в Bitmap.</summary>
    private static Bitmap? LoadLogoBitmap()
    {
        try
        {
            using var stream = Avalonia.Platform.AssetLoader.Open(
                new Uri("avares://NovelLauncher/Assets/logo.ico"));
            if (OperatingSystem.IsWindows())
                return ImageDecoder.IcoStreamToBitmap(stream);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => null;
}
