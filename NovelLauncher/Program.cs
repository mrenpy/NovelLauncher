using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Logging;
using Avalonia.Threading;
using NovelLauncher.Helpers;
using System;
using System.Diagnostics;
using System.Threading;

namespace NovelLauncher;

sealed class Program
{
    // Одноэкземплярность: мьютекс метит живой процесс, именованное событие —
    // сигнал «покажи окно» от второго запуска. Локальная сессия — на пользователя.
    private const string MutexName = @"Local\NovelLauncher.SingleInstance";
    private const string ShowEventName = @"Local\NovelLauncher.ShowWindow";

    private static Mutex? _instanceMutex;

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static int Main(string[] args)
    {
        var options = StartupOptions.Parse(args);

        // Перезапуск после сбоя отрисовки: прежний экземпляр ещё держит мьютекс —
        // ждём его выхода, иначе мы бы просто «разбудили» его окно и вышли.
        if (options.RecoveredFromPid is { } previousPid)
            WaitForPreviousInstance(previousPid);

        _instanceMutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
        {
            if (options.RecoveredFromPid is not null)
                AppLog.Warn("Перезапуск после сбоя отрисовки не удался: лаунчер уже запущен другим экземпляром.");

            // Уже запущен — просим существующий экземпляр показать окно и выходим.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
            return 0;
        }

        // Логи Avalonia — в файл logs\launcher.log (раньше уходили в никуда),
        // заодно их читает сторож отрисовки.
        Logger.Sink = new AvaloniaFileLogSink();

        options.SoftwareRendering = options.SoftwareRenderingOverride
                                    ?? StartupOptions.ReadSoftwareRenderingSetting();
        AppLog.Info($"Запуск. Отрисовка: {(options.SoftwareRendering ? "процессор" : "видеокарта")}" +
                    (options.RecoveredFromPid is { } p ? $"; перезапуск после сбоя отрисовки (прежний PID {p})" : string.Empty));
        CpuMonitor.Start();

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        StartShowWindowListener(showEvent);

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            _instanceMutex.ReleaseMutex();
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
    }

    /// <summary>
    /// Ждём выхода прежнего экземпляра. Он сам закрывается за ≤5 с; если завис
    /// дольше — закрываем принудительно (только если это действительно наш exe),
    /// иначе остались бы без лаунчера: мьютекс занят, новый экземпляр бы вышел.
    /// </summary>
    private static void WaitForPreviousInstance(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.WaitForExit(TimeSpan.FromSeconds(15))) return;

            if (string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Warn($"Прежний экземпляр (PID {pid}) не закрылся за 15 с — закрываем принудительно.");
                process.Kill();
                process.WaitForExit(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            // Процесса уже нет — ждать нечего.
        }
    }

    /// <summary>Фоновый слушатель: второй запуск лаунчера дёргает событие — поднимаем окно (даже из трея).</summary>
    private static void StartShowWindowListener(EventWaitHandle showEvent)
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                showEvent.WaitOne();
                Dispatcher.UIThread.Post(() =>
                {
                    if (Application.Current?.ApplicationLifetime
                            is IClassicDesktopStyleApplicationLifetime desktop
                        && desktop.MainWindow is Views.MainWindow window)
                    {
                        window.RestoreFromTray();
                    }
                });
            }
        })
        { IsBackground = true, Name = "SingleInstanceListener" };
        thread.Start();
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                // Видеокарта (ANGLE/Direct3D 11) с запасным вариантом «процессор», как по умолчанию,
                // либо сразу процессор — по настройке или после повторного сбоя отрисовки.
                RenderingMode = StartupOptions.Current.SoftwareRendering
                    ? new[] { Win32RenderingMode.Software }
                    : new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software },
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont();
}
