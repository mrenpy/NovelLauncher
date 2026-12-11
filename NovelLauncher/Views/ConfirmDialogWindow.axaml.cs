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

    private ConfirmDialogViewModel? _vm;

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_vm is not null)
            _vm.CloseRequested -= OnCloseRequested;

        _vm = DataContext as ConfirmDialogViewModel;
        if (_vm is not null)
            _vm.CloseRequested += OnCloseRequested;
    }

    private void OnCloseRequested(object? sender, bool result) => Close(result);

    protected override void OnClosed(System.EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.CloseRequested -= OnCloseRequested;
            _vm = null;
        }
        base.OnClosed(e);
    }
}
