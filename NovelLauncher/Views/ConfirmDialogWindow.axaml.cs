using Avalonia.Controls;
using Avalonia.Input;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class ConfirmDialogWindow : Window
{
    public ConfirmDialogWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // Безопасный выбор по умолчанию: Enter/пробел нажмут «Отмена», а не удаление/выход.
        // NavigationMethod.Tab — чтобы фокус был виден (подсветка и рамка на «Отмена»).
        Opened += (_, _) => CancelButton.Focus(NavigationMethod.Tab);
    }

    /// <summary>Драг окна за шапку (окно без системной рамки).</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control grip)
            WindowDrag.Begin(this, grip, e);
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is ConfirmDialogViewModel vm)
            vm.CloseRequested += (_, result) => Close(result);
    }
}
