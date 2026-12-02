using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using NovelLauncher.Helpers;

namespace NovelLauncher.Converters;

/// <summary>
/// Имя файла из БД (cover_123.jpg) -> Bitmap из папки Images.
/// Абсолютные пути тоже принимает (на случай старых записей).
/// </summary>
public class ImagePathConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<string, Bitmap> Cache = new();

    /// <summary>Иконка лаунчера — фолбэк для игр без своей обложки (ConverterParameter="Logo").</summary>
    private static readonly Lazy<Bitmap?> LogoBitmap = new(LoadLogoBitmap);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var useLogo = parameter as string == "Logo";

        if (value is string path && !string.IsNullOrWhiteSpace(path))
        {
            var fullPath = Path.IsPathFullyQualified(path)
                ? path
                : Path.Combine(PathHelper.ImagesDirectory, path);

            if (File.Exists(fullPath))
            {
                try
                {
                    return Cache.GetOrAdd(fullPath, static p => LoadBitmap(p));
                }
                catch
                {
                    // Упали на загрузке — отдаём фолбэк, если просили.
                }
            }
        }

        return useLogo ? LogoBitmap.Value : null;
    }

    /// <summary>Достаёт встроенный Assets\logo.ico (геймпад) и декодирует в Bitmap.</summary>
    private static Bitmap? LoadLogoBitmap()
    {
        try
        {
            using var stream = Avalonia.Platform.AssetLoader.Open(
                new Uri("avares://NovelLauncher/Assets/logo.ico"));
            if (OperatingSystem.IsWindows())
                return IcoStreamToBitmap(stream);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Загружает картинку; .ico Skia не читает — декодируем через GDI.</summary>
    private static Bitmap LoadBitmap(string path)
    {
        if (!path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            return new Bitmap(path);

        if (OperatingSystem.IsWindows())
            return LoadIcoWindows(path);

        return new Bitmap(path);
    }

    /// <summary>.ico из потока -> PNG в памяти -> Avalonia Bitmap (только Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Bitmap IcoStreamToBitmap(Stream stream)
    {
        using var icon = new System.Drawing.Icon(stream, 256, 256);
        using var bmp = icon.ToBitmap();
        var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;
        return new Bitmap(ms);
    }

    /// <summary>.ico -> PNG в памяти -> Avalonia Bitmap (только Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Bitmap LoadIcoWindows(string path)
    {
        using var icon = new System.Drawing.Icon(path, new System.Drawing.Size(256, 256));
        using var bmp = icon.ToBitmap();
        var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;
        return new Bitmap(ms);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => null;
}
