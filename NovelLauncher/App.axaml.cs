using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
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

#if DEBUG
        DebugHangHooks.StartupBlock();
#endif
        // Сторожу зависаний — диспетчер UI-потока (сам он Dispatcher.UIThread не трогает).
        HangWatchdog.AttachDispatcher(Dispatcher.UIThread);
        Dispatcher.UIThread.UnhandledException += (_, e) =>
            AppLog.Write("FTL", "App", "Необработанное исключение в UI-потоке", e.Exception, key: "Unhandled|" + e.Exception.GetType());

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var options = StartupOptions.Current;
            var vm = new MainViewModel();
            var mainWindow = new MainWindow { DataContext = vm };
            mainWindow.ApplyStartState(options);
            desktop.MainWindow = mainWindow;
            SetupTrayIcon(mainWindow);

            // Перезапуск после сбоя: продолжаем учёт запущенных игр и сообщаем, что
            // случилось, — когда пользователь впервые откроет окно (оно могло стартовать в трее).
            if (options.RecoveredFromPid is not null)
            {
                _ = vm.AttachRunningGamesAsync(options.AttachedGames);
                EventHandler? onActivated = null;
                onActivated = (_, _) =>
                {
                    mainWindow.Activated -= onActivated;
                    vm.ShowInfo?.Invoke(RecoveryMessage(options.RecoveryReason) +
                        (StartupOptions.Current.SoftwareRendering ? " Пока отрисовка идёт через процессор." : string.Empty));
                };
                mainWindow.Activated += onActivated;
            }

            // Отрисовка не восстанавливается — перезапуск делает сторож (без UI-потока).
            RenderWatchdog.RecoveryRequested += () => HangWatchdog.RequestRecovery("render-errors");

            // Настоящий выход: перезапускать больше нельзя (а зависший выход сторож дожмёт).
            // Не ShutdownRequested: запрос завершения сеанса ещё могут отменить.
            desktop.Exit += (_, _) => HangWatchdog.BeginExit();

#if DEBUG
            DebugHangHooks.Install(mainWindow);
#endif
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static string RecoveryMessage(string? reason) => reason switch
    {
        "ui-hang" => "Интерфейс завис и был перезапущен.",
        "render-spin" => "Отрисовка зависла и грузила процессор — лаунчер перезапущен.",
        "rescue" => "Прежний экземпляр лаунчера не отвечал и был закрыт.",
        "orphan" => "Прошлый запуск лаунчера завершился аварийно — учёт идущих игр продолжен.",
        "startup" => "Лаунчер не смог запуститься с первого раза и был перезапущен.",
        _ => "Интерфейс был перезапущен после сбоя видеодрайвера.",
    };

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
