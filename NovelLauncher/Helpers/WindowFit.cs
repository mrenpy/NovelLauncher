using System;
using Avalonia.Controls;

namespace NovelLauncher.Helpers;

/// <summary>
/// Вторичные окна фиксированной высоты (статистика 680, редактор 580) не должны
/// вылезать за экран: на ноутбуке 1366×768 с масштабом 125% по высоте доступно
/// около 576 DIP. Содержимое у этих окон прокручивается, поэтому достаточно
/// уменьшить высоту окна. Вызывать до ShowDialog — тогда CenterOwner
/// центрирует уже окно нового размера.
/// </summary>
public static class WindowFit
{
    public static T FitHeightToOwnerScreen<T>(this T dialog, Window owner, double margin = 16)
        where T : Window
    {
        if (double.IsNaN(dialog.Height)) return dialog; // SizeToContent — подгонять нечего

        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        if (screen is null) return dialog;

        var available = screen.WorkingArea.Height / screen.Scaling - margin;
        if (dialog.Height > available)
            dialog.Height = Math.Max(available, dialog.MinHeight);
        return dialog;
    }
}
