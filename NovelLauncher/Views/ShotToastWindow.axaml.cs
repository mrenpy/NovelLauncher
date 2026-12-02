using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Controls;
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

        if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
            this.FindControl<Image>("PreviewImage")!.Source = new Bitmap(imagePath);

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
            Opacity = 1;
            await Task.Delay(2100);
            Opacity = 0;
            await Task.Delay(300);
            Close();
        };
    }
}
