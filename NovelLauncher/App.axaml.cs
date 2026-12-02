using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using NovelLauncher.Data;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;
using NovelLauncher.Views;

namespace NovelLauncher;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        PathHelper.EnsureDirectories();
        LauncherDbContext.Initialize();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow
            {
                DataContext = new MainViewModel(),
            };
            desktop.MainWindow = mainWindow;
            SetupTrayIcon(mainWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Иконка в системном трее: ЛКМ/«Открыть» — развернуть окно,
    /// «Выход» — реальное закрытие (с подтверждением при запущенной игре).
    /// </summary>
    private void SetupTrayIcon(MainWindow mainWindow)
    {
        var openItem = new NativeMenuItem { Header = "Открыть" };
        openItem.Click += (_, _) => mainWindow.RestoreFromTray();
        var exitItem = new NativeMenuItem { Header = "Выход" };
        exitItem.Click += (_, _) => mainWindow.RequestRealExit();

        var menu = new NativeMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        using var iconStream = AssetLoader.Open(new Uri("avares://NovelLauncher/Assets/logo.ico"));
        var tray = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = "NovelLauncher",
            Menu = menu
        };
        tray.Clicked += (_, _) => mainWindow.RestoreFromTray();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
    }
}