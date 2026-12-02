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
    /// <summary>Повторный сбой в течение этого времени после перезапуска — дальше рисуем процессором.</summary>
    private static readonly TimeSpan RepeatedFailureWindow = TimeSpan.FromMinutes(30);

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
            var options = StartupOptions.Current;
            var vm = new MainViewModel();
            var mainWindow = new MainWindow { DataContext = vm };
            mainWindow.ApplyStartState(options);
            desktop.MainWindow = mainWindow;
            SetupTrayIcon(mainWindow);

            // Перезапуск после сбоя отрисовки: продолжаем учёт запущенных игр и сообщаем,
            // что случилось, — когда пользователь впервые откроет окно (оно могло стартовать в трее).
            if (options.RecoveredFromPid is not null)
            {
                _ = vm.AttachRunningGamesAsync(options.AttachedGames);
                EventHandler? onActivated = null;
                onActivated = (_, _) =>
                {
                    mainWindow.Activated -= onActivated;
                    vm.ShowInfo?.Invoke("Интерфейс был перезапущен после сбоя видеодрайвера." +
                        (StartupOptions.Current.SoftwareRendering ? " Пока отрисовка идёт через процессор." : string.Empty));
                };
                mainWindow.Activated += onActivated;
            }

            RenderWatchdog.RecoveryRequested += () =>
                Dispatcher.UIThread.Post(() => _ = RestartAfterRenderFailureAsync(desktop, mainWindow, vm));
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Отрисовка зависла в цикле ошибок (см. RenderWatchdog): записываем время
    /// идущих игр, запускаем новый экземпляр в том же состоянии окна и выходим.
    /// Игры не закрываются. Повторный сбой вскоре после перезапуска — новый
    /// экземпляр рисует процессором (до следующего обычного запуска).
    /// </summary>
    private static async Task RestartAfterRenderFailureAsync(
        IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, MainViewModel vm)
    {
        var options = StartupOptions.Current;
        var recentlyRestarted = options.RecoveredAtUtc is { } previous
                                && DateTime.UtcNow - previous < RepeatedFailureWindow;

        // Предохранитель от бесконечных перезапусков: уже рисуем процессором и уже
        // перезапускались недавно — значит, дело не в видеодрайвере, перезапуск не поможет.
        if (options.SoftwareRendering && recentlyRestarted)
        {
            AppLog.Warn("Ошибки отрисовки продолжаются и при отрисовке процессором — " +
                        "повторно не перезапускаемся. Нужна диагностика по этому логу.");
            return;
        }

        // Процессором — если уже так рисуем, если сбой повторился вскоре после перезапуска
        // или если пользователь включил это в настройках (не закрывая лаунчер).
        var software = options.SoftwareRendering || recentlyRestarted
                       || StartupOptions.ReadSoftwareRenderingSetting();

        // Окно было открыто, но не активно (обычно поверх идёт игра): развёрнутое окно
        // Windows показывает только с активацией — оно выдернуло бы из игры. Поэтому
        // новый экземпляр стартует свёрнутым и по клику вернётся в прежний вид.
        var state = window.CurrentStartState;
        var restoreTo = window.RestoreState;
        if (state is StartWindowState.Maximized or StartWindowState.Normal && !window.IsActive)
        {
            restoreTo = state;
            state = StartWindowState.Minimized;
        }

        List<AttachedGame> games;
        try
        {
            games = await vm.CheckpointForRestartAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось записать время игр перед перезапуском", ex);
            games = new List<AttachedGame>();
        }

        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            AppLog.Warn("Перезапуск невозможен: не удалось определить путь к exe.");
            RenderWatchdog.Rearm();
            return;
        }

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            foreach (var arg in StartupOptions.RecoveryArgs(Environment.ProcessId, software, state,
                         restoreTo, window.NormalBounds, games))
                psi.ArgumentList.Add(arg);
            using var _ = Process.Start(psi);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось запустить новый экземпляр лаунчера", ex);
            RenderWatchdog.Rearm(); // попробуем снова на следующей серии ошибок
            return;
        }

        AppLog.Info($"Перезапуск после сбоя отрисовки: дальше {(software ? "процессор" : "видеокарта")}, " +
                    $"окно: {state}, подхватывается игр: {games.Count}.");

        // Страховка: штатное завершение может зависнуть на сломанной отрисовке.
        // Новый экземпляр ждёт выхода этого процесса, поэтому выход обязателен.
        // Именно Kill (TerminateProcess), а не Environment.Exit: тот запускает
        // обработчики выхода, которые сами могут повиснуть на занятом UI-потоке.
        new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(5));
            try { Process.GetCurrentProcess().Kill(); }
            catch { Environment.Exit(0); }
        }) { IsBackground = true, Name = "RestartExitGuard" }.Start();

        window.PrepareExitForRestart();
        desktop.Shutdown();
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
