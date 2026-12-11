using Avalonia.Controls;
using Avalonia.Input;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class TextInputDialogWindow : Window
{
    public TextInputDialogWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // Сразу можно вставлять ссылку: фокус в поле, прежний текст выделен.
        Opened += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    /// <summary>Драг окна за шапку (окно без системной рамки).</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control grip)
            WindowDrag.Begin(this, grip, e);
    }

    private TextInputViewModel? _vm;

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_vm is not null)
            _vm.CloseRequested -= OnCloseRequested;

        _vm = DataContext as TextInputViewModel;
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
