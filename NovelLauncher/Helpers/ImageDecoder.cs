using System;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace NovelLauncher.Helpers;

/// <summary>
/// Декодирование картинок «под размер показа».
///
/// Раньше каждая картинка декодировалась в исходном разрешении: иконка 32×32
/// из обложки 1920×1080 занимала ~8 МБ (и ещё столько же — текстура на GPU).
/// Здесь картинка сразу декодируется до минимального размера, которым
/// можно заполнить нужную рамку (как Stretch="UniformToFill"), — для JPEG/WebP
/// Skia умеет делать это прямо при распаковке, без полного декодирования.
///
/// Все методы потокобезопасны и могут вызываться из фоновых потоков.
/// </summary>
public static class ImageDecoder
{
    /// <summary>
    /// Сила размытия фона в DIP — та же формула, что у Avalonia для
    /// BlurEffect Radius="48": sigma = 0.288675 × radius + 0.5.
    /// </summary>
    public const double BackgroundBlurSigmaDip = 0.288675 * 48 + 0.5;

    /// <summary>Ширина заранее размытой копии фона в пикселях (дальше она растягивается).</summary>
    private const int BlurredWidth = 640;

    /// <summary>Ширина уменьшенной копии фона, из которой пересчитывается размытие при ресайзе.</summary>
    private const int BlurSourceWidth = 960;

    private static readonly SKSamplingOptions Downscale =
        new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>
    /// Декодирует файл так, чтобы картинка заполняла рамку boxW×boxH пикселей
    /// без потери чёткости, но не больше исходного размера. null — не удалось.
    /// </summary>
    public static SKBitmap? DecodeToFill(string path, int boxW, int boxH)
    {
        using var codec = SKCodec.Create(path);
        if (codec is null) return null;

        var src = codec.Info;
        if (src.Width <= 0 || src.Height <= 0) return null;

        var scale = Math.Min(1.0, Math.Max((double)boxW / src.Width, (double)boxH / src.Height));
        var targetW = Math.Max(1, (int)Math.Ceiling(src.Width * scale));
        var targetH = Math.Max(1, (int)Math.Ceiling(src.Height * scale));

        // Масштаб, который кодек умеет «бесплатно» (JPEG — n/8, WebP — любой).
        // Он может оказаться меньше нужного — тогда берём крупнее.
        var s = (float)scale;
        var native = codec.GetScaledDimensions(s);
        while ((native.Width < targetW || native.Height < targetH) && s < 1f)
        {
            s = Math.Min(1f, s + 0.125f);
            native = codec.GetScaledDimensions(s);
        }
        if (native.Width < targetW || native.Height < targetH)
            native = new SKSizeI(src.Width, src.Height);

        // Цветовое пространство кодека — как у SKBitmap.Decode, которым декодировал
        // Avalonia: иначе Skia пропускает ICC-преобразование (CMYK JPEG «плывут» по цвету).
        var info = new SKImageInfo(native.Width, native.Height, SKColorType.Bgra8888, SKAlphaType.Premul,
            codec.Info.ColorSpace);
        var decoded = new SKBitmap(info);
        var result = codec.GetPixels(info, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            decoded.Dispose();
            return null;
        }

        if (native.Width <= targetW && native.Height <= targetH)
            return decoded;

        // Досжимаем до точного размера с мип-мапами — без «лесенки».
        using (decoded)
        {
            var resized = new SKBitmap(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(resized);
            using var image = SKImage.FromBitmap(decoded);
            canvas.DrawImage(image, new SKRect(0, 0, targetW, targetH), Downscale);
            canvas.Flush();
            return resized;
        }
    }

    /// <summary>
    /// Освобождает картинку чуть позже, на UI-потоке, после текущей отрисовки.
    /// Вызывать, когда Image уже отвязан от неё (Source заменён или обнулён).
    /// </summary>
    public static void DisposeLater(Bitmap? bitmap)
    {
        if (bitmap is null) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(bitmap.Dispose,
            Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>Копирует пиксели Skia в неизменяемый Bitmap Avalonia.</summary>
    public static Bitmap ToAvalonia(SKBitmap bitmap) =>
        new(PixelFormat.Bgra8888, AlphaFormat.Premul, bitmap.GetPixels(),
            new PixelSize(bitmap.Width, bitmap.Height), new Vector(96, 96), bitmap.RowBytes);

    /// <summary>
    /// Уменьшенная (до 960 px) неизменяемая копия фона — исходник для размытия.
    /// Хранится рядом с фоном: при смене размера окна размытие пересчитывается
    /// из неё за пару миллисекунд, без повторного чтения файла.
    /// </summary>
    public static SKBitmap MakeBlurSource(SKBitmap sharp)
    {
        var w = Math.Min(BlurSourceWidth, sharp.Width);
        var h = Math.Max(1, (int)Math.Round((double)sharp.Height * w / sharp.Width));
        var small = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(small))
        using (var image = SKImage.FromBitmap(sharp))
        {
            canvas.DrawImage(image, new SKRect(0, 0, w, h), Downscale);
            canvas.Flush();
        }
        small.SetImmutable();
        return small;
    }

    /// <summary>
    /// Готовит заранее размытую копию фона вместо живого BlurEffect.
    ///
    /// Повторяет то, что делал BlurEffect поверх Image Stretch="UniformToFill":
    /// берётся та же центральная часть картинки, что видна в окне,
    /// размывается с прозрачными краями (как у эффекта) и показывается
    /// растянутой на всё окно. Размытие маленькой копии и растягивание
    /// визуально не отличаются от размытия полноразмерной — а стоят копейки,
    /// и считаются один раз, а не на каждой перерисовке окна.
    /// </summary>
    /// <param name="source">Уже декодированный фон.</param>
    /// <param name="viewportWidthDip">Ширина области фона в DIP (окно).</param>
    /// <param name="viewportHeightDip">Высота области фона в DIP.</param>
    public static Bitmap? MakeBlurredBackground(SKBitmap source, double viewportWidthDip, double viewportHeightDip)
    {
        if (viewportWidthDip < 1 || viewportHeightDip < 1) return null;

        // Центральная часть, которую показывает UniformToFill.
        var viewAspect = viewportWidthDip / viewportHeightDip;
        var srcAspect = (double)source.Width / source.Height;
        SKRect crop;
        if (srcAspect > viewAspect)
        {
            var w = source.Height * viewAspect;
            crop = SKRect.Create((float)((source.Width - w) / 2), 0, (float)w, source.Height);
        }
        else
        {
            var h = source.Width / viewAspect;
            crop = SKRect.Create(0, (float)((source.Height - h) / 2), source.Width, (float)h);
        }

        var outW = Math.Max(1, (int)Math.Min(BlurredWidth, Math.Round(crop.Width)));
        var outH = Math.Max(1, (int)Math.Round(outW / viewAspect));
        // Пикселей маленькой копии на один DIP окна.
        var sigma = (float)(BackgroundBlurSigmaDip * outW / viewportWidthDip);

        using var surface = SKSurface.Create(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return null;
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using var image = SKImage.FromBitmap(source);
        using var blur = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Decal);
        using var paint = new SKPaint { ImageFilter = blur };
        canvas.DrawImage(image, crop, new SKRect(0, 0, outW, outH), Downscale, paint);
        canvas.Flush();

        using var pixmap = surface.PeekPixels();
        return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, pixmap.GetPixels(),
            new PixelSize(outW, outH), new Vector(96, 96), pixmap.RowBytes);
    }

    /// <summary>
    /// Миниатюра для показа в рамке boxW×boxH пикселей (Avalonia Bitmap) или null.
    /// .ico Skia через Avalonia не читал — для них оставлен путь через GDI.
    /// </summary>
    public static Bitmap? LoadThumbnail(string path, int boxW, int boxH)
    {
        if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && OperatingSystem.IsWindows())
            return LoadIcoWindows(path);

        using var sk = DecodeToFill(path, boxW, boxH);
        if (sk is not null) return ToAvalonia(sk);

        // Формат, который SKCodec не понял, — пробуем штатный декодер Avalonia.
        using var fs = File.OpenRead(path);
        return new Bitmap(fs);
    }

    /// <summary>.ico -> PNG в памяти -> Avalonia Bitmap (только Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static Bitmap LoadIcoWindows(string path)
    {
        using var icon = new System.Drawing.Icon(path, new System.Drawing.Size(256, 256));
        return IconToBitmap(icon);
    }

    /// <summary>.ico из потока -> Avalonia Bitmap (только Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static Bitmap IcoStreamToBitmap(Stream stream)
    {
        using var icon = new System.Drawing.Icon(stream, 256, 256);
        return IconToBitmap(icon);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Bitmap IconToBitmap(System.Drawing.Icon icon)
    {
        using var bmp = icon.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;
        return new Bitmap(ms);
    }
}
