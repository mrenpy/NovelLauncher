using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class AddEditGameWindow : Window
{
    private readonly WindowNotificationManager _notifications;

    public AddEditGameWindow()
    {
        InitializeComponent();
        _notifications = new WindowNotificationManager(this)
        {
            Position = NotificationPosition.BottomRight,
            MaxItems = 3
        };
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Драг окна за шапку (окно без системной рамки).</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control grip)
            WindowDrag.Begin(this, grip, e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not AddEditGameViewModel vm) return;

        // Окно владеет IStorageProvider — передаём его во ViewModel для file/folder picker'ов.
        vm.StorageProvider ??= StorageProvider;
        vm.AskUrlAsync = ShowUrlInputAsync;
        vm.ShowError = ShowError;
        vm.CloseRequested += (_, result) => Close(result);
    }

    private async Task<string?> ShowUrlInputAsync()
    {
        var vm = new TextInputViewModel(
            "Изображение по URL",
            "Ссылка на изображение (http/https):",
            "Скачать");
        var dialog = new TextInputDialogWindow { DataContext = vm };
        return await dialog.ShowDialog<bool>(this) ? vm.Text.Trim() : null;
    }

    private void ShowError(string message)
    {
        _notifications.Show(new Notification(
            "NovelLauncher", message, NotificationType.Error, TimeSpan.FromSeconds(6)));
    }
}
