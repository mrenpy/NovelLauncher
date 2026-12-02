using Avalonia.Controls;
using Avalonia.Input;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Драг окна за шапку (окно без системной рамки).</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control grip)
            WindowDrag.Begin(this, grip, e);
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;

        vm.StorageProvider ??= StorageProvider;
        vm.CloseRequested += (_, result) => Close(result);
    }
}
