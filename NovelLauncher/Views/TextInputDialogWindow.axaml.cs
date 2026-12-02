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

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is TextInputViewModel vm)
            vm.CloseRequested += (_, result) => Close(result);
    }
}
