using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.Versioning;

namespace NovelLauncher.Helpers;

/// <summary>
/// Уведомление «Скриншот сохранён», которое оверлей рисует прямо в кадре игры, —
/// готовая картинка. В поставке лежит overlay\toast.png с подписью «F12 — сделать
/// ещё один» (её печёт Native\overlay\mktoast.ps1). Если клавишу скриншота поменяли,
/// лаунчер кладёт рядом toast_user.png с новой подписью: DLL оверлея берёт её
/// вместо стандартной, когда загружается в игру.
/// </summary>
public static class OverlayToast
{
    private const string UserFile = "toast_user.png";

    /// <summary>Для какой клавиши нарисован toast_user.png: без неё картинку пришлось бы печь при каждом запуске.</summary>
    private const string StampFile = "toast_user.key";

    /// <summary>Версия рисунка: поменялся вид — старые картинки перерисовываются.</summary>
    private const string StampVersion = "v1 ";

    // Те же размеры и цвета, что в mktoast.ps1: рисуем втрое крупнее и уменьшаем — края гладкие.
    private const int W = 420, H = 104, S = 3;

    /// <summary>
    /// Приводит картинку в соответствие с клавишей скриншота: нет своей клавиши —
    /// нет и своей картинки. Работает в фоне, ошибки не мешают лаунчеру.
    /// </summary>
    public static void Sync()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return;
        try
        {
            var dir = Path.Combine(PathHelper.BaseDirectory, "overlay");
            if (!Directory.Exists(dir)) return;   // сборка без оверлея
            var image = Path.Combine(dir, UserFile);
            var stamp = Path.Combine(dir, StampFile);

            var key = HotKeys.Screenshot;
            if (key == HotKey.DefaultScreenshot)
            {
                File.Delete(image);
                File.Delete(stamp);
                return;
            }

            var wanted = StampVersion + key.Serialize();
            if (File.Exists(image) && File.Exists(stamp) && File.ReadAllText(stamp) == wanted) return;

            // Игра может читать картинку в эту секунду — пишем рядом и подменяем целиком.
            var temp = image + ".tmp";
            using (var bitmap = Render(key.ToString()))
                bitmap.Save(temp, ImageFormat.Png);
            File.Move(temp, image, true);
            File.WriteAllText(stamp, wanted);
        }
        catch (Exception ex)
        {
            AppLog.Info($"Уведомление о скриншоте для игры не обновлено: {ex.Message}");
        }
    }

    [SupportedOSPlatform("windows6.1")]
    private static Bitmap Render(string keyText)
    {
        using var big = new Bitmap(W * S, H * S, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(big))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            // Панель со скруглёнными углами
            var rect = new Rectangle(0, 0, W * S - 1, H * S - 1);
            var r = 10 * S;
            using (var path = new GraphicsPath())
            {
                path.AddArc(rect.X, rect.Y, r * 2, r * 2, 180, 90);
                path.AddArc(rect.Right - r * 2, rect.Y, r * 2, r * 2, 270, 90);
                path.AddArc(rect.Right - r * 2, rect.Bottom - r * 2, r * 2, r * 2, 0, 90);
                path.AddArc(rect.X, rect.Bottom - r * 2, r * 2, r * 2, 90, 90);
                path.CloseFigure();
                using var fill = new SolidBrush(Color.FromArgb(232, 20, 23, 28));
                using var edge = new Pen(Color.FromArgb(40, 255, 255, 255), 2);
                g.FillPath(fill, path);
                g.DrawPath(edge, path);
            }

            // Акцентная полоска слева
            using (var accent = new SolidBrush(Color.FromArgb(255, 123, 85, 217)))
                g.FillRectangle(accent, 14 * S, 20 * S, 5 * S, 64 * S);

            using var title = new Font("Segoe UI", 13 * S, FontStyle.Bold, GraphicsUnit.Pixel);
            using var hint = new Font("Segoe UI", 10 * S, FontStyle.Regular, GraphicsUnit.Pixel);
            using var hintBrush = new SolidBrush(Color.FromArgb(160, 255, 255, 255));
            g.DrawString("Скриншот сохранён", title, Brushes.White, 32 * S, 18 * S);
            g.DrawString(keyText + " — сделать ещё один", hint, hintBrush, 32 * S, 58 * S);
        }

        var result = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(result))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(big, 0, 0, W, H);
        }
        return result;
    }
}
