using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace NovelLauncher.Views;

/// <summary>
/// Оверлей-тост «скриншот сохранён» — отдельное topmost-окно,
/// поэтому виден поверх окна игры (в отличие от тостов внутри лаунчера).
/// Не крадёт фокус и клики: ShowActivated=false + IsHitTestVisible=false.
/// Сам появляется и растворяется.
/// </summary>
public partial class ShotToastWindow : Window
{
    public ShotToastWindow() : this(null) { }

    public ShotToastWindow(string? imagePath)
    {
        InitializeComponent();
        KeyRun.Text = Helpers.HotKeys.Screenshot.ToString();

        // Превью 88×50: декодируем скриншот под этот размер, а не целиком,
        // и освобождаем вместе с окном.
        if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
        {
            try
            {
                var preview = Helpers.ImageDecoder.LoadThumbnail(imagePath, 176, 100);
                this.FindControl<Image>("PreviewImage")!.Source = preview;
                Closed += (_, _) =>
                {
                    this.FindControl<Image>("PreviewImage")!.Source = null;
                    Helpers.ImageDecoder.DisposeLater(preview);
                };
            }
            catch
            {
                // Файл ещё пишется/битый — тост без превью.
            }
        }

        Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(220)
            }
        };

        Opened += async (_, _) =>
        {
            ApplyOpaqueFallbackIfNeeded();
            Opacity = 1;
            await Task.Delay(2100);
            Opacity = 0;
            await Task.Delay(300);
            Close();
        };
    }

    /// <summary>
    /// Прозрачность окна не поддержалась (система/режим отрисовки) — вместо
    /// чёрных углов делаем тост прямоугольным и непрозрачным.
    /// </summary>
    private void ApplyOpaqueFallbackIfNeeded()
    {
        if (ActualTransparencyLevel != WindowTransparencyLevel.None)
            return;

        var border = this.FindControl<Border>("ToastBorder");
        if (border is null) return;
        border.CornerRadius = new CornerRadius(0);
        border.Background = new SolidColorBrush(Color.FromUInt32(0xFF14171C));
    }
}
