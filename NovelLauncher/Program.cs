using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using System;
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
        _instanceMutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
        {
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
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
