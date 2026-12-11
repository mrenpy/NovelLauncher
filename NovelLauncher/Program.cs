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
#if DEBUG
        // Не запуск лаунчера, а замер потока зависшего экземпляра по просьбе его сторожа:
        // ни мьютекса, ни лога, ни окна. Доступно только в отладочных сборках.
        if (ThreadProbe.TryRunAsHelper(args) is { } probeExitCode) return probeExitCode;
#endif

        var options = StartupOptions.Parse(args);

        // Аварийный перезапуск: прежний экземпляр ещё держит мьютекс —
        // ждём его выхода, иначе мы бы просто «разбудили» его окно и вышли.
        if (options.RecoveredFromPid is { } previousPid)
            WaitForPreviousInstance(previousPid);

        _instanceMutex = new Mutex(true, MutexName, out var isFirst);
        // Владелец мьютекса умер, не отпустив его (убит, упал): мьютекс брошен — он наш.
        var ownsMutex = isFirst || TryTakeMutex(_instanceMutex, TimeSpan.Zero);
        if (!ownsMutex)
        {
            // Пользователь запустил лаунчер, а прежний экземпляр завис — закрываем его
            // и работаем вместо него (с его играми).
            if (options.RecoveredFromPid is null && RescueHungInstance() is { } rescued)
                options = StartupOptions.ForRescue(rescued.Pid, rescued.Games, "rescue");

            if (options.RecoveredFromPid is { } prevPid)
            {
                // Прежний процесс завершён (или завершается): мьютекс брошен — забираем.
                ownsMutex = TryTakeMutex(_instanceMutex, TimeSpan.FromSeconds(5));
                if (!ownsMutex && OtherInstanceRunning(prevPid))
                {
                    // Мьютекс у другого живого экземпляра (например, перезапуска самого
                    // зависшего) — он и есть лаунчер.
                    SignalExistingInstance();
                    _instanceMutex.Dispose();
                    _instanceMutex = null;
                    return 0;
                }
                if (!ownsMutex)
                    AppLog.Warn("Мьютекс ещё у прежнего процесса (завершается слишком долго) — работаем без него.");
            }
            else
            {
                // Уже запущен — просим существующий экземпляр показать окно и выходим.
                SignalExistingInstance();
                _instanceMutex.Dispose();
                _instanceMutex = null;
                return 0;
            }
        }
        else if (options.RecoveredFromPid is null
                 && SessionRegistry.TakeOrphaned(TimeSpan.FromHours(12)) is { } orphan)
        {
            // Прошлый экземпляр умер нештатно (его закрыли из «Не отвечает», убили,
            // упал), а его игры ещё идут — продолжаем их учёт.
            options = StartupOptions.ForRescue(orphan.Pid, orphan.Games, "orphan");
        }

        // Логи Avalonia — в файл logs\launcher.log (раньше уходили в никуда),
        // заодно их читает сторож отрисовки.
        Logger.Sink = new AvaloniaFileLogSink();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Write("FTL", "App", "Необработанное исключение", e.ExceptionObject as Exception,
                key: "Unhandled|" + e.ExceptionObject?.GetType());
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            AppLog.Write("WRN", "App", "Необработанное исключение в задаче", e.Exception,
                key: "Unobserved|" + e.Exception.InnerException?.GetType());

        options.SoftwareRendering = options.SoftwareRenderingOverride
                                    ?? StartupOptions.ReadSoftwareRenderingSetting();
        AppLog.Info($"Запуск {VersionText()}. Отрисовка: {(options.SoftwareRendering ? "процессор" : "видеокарта")}" +
                    (options.RecoveredFromPid is { } p
                        ? $"; перезапуск ({options.RecoveryReason ?? "сбой отрисовки"}, {options.RecoveryCount} подряд, " +
                          $"прежний PID {p}, игр подхватывается: {options.AttachedGames.Count})"
                        : string.Empty));
        HangWatchdog.Start();
        CpuMonitor.Start();

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        StartShowWindowListener(showEvent);

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            // Штатный выход: незаконченных сессий для следующего запуска нет.
            SessionRegistry.DeleteSessionsFile();
            AppLog.Info("Выход.");
            if (ownsMutex) _instanceMutex.ReleaseMutex();
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
    }

    /// <summary>Версия, ОС и среда — первой строкой лога, чтобы по логу с ноутбука было видно, что запущено.</summary>
    private static string VersionText()
    {
        var version = typeof(Program).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute info, ..]
            ? info.InformationalVersion
            : typeof(Program).Assembly.GetName().Version?.ToString() ?? "?";
        return $"{version} ({Environment.OSVersion.Version}, {Environment.ProcessorCount} потоков CPU, " +
               $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription})";
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SignalExistingInstance()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ShowEventName);
            ev.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { }
    }

    /// <summary>Забрать мьютекс у завершившегося прежнего экземпляра (брошенный мьютекс — тоже наш).</summary>
    private static bool TryTakeMutex(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            return true; // владелец завершился, не отпустив — теперь мьютекс наш
        }
    }

    /// <summary>Есть ли живой процесс нашего exe, кроме себя и прежнего (зависшего) экземпляра.</summary>
    private static bool OtherInstanceRunning(int previousPid)
    {
        using var self = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName(self.ProcessName))
        {
            using (p)
            {
                if (p.Id == self.Id || p.Id == previousPid) continue;
                try
                {
                    if (!p.HasExited && string.Equals(p.MainModule?.FileName, Environment.ProcessPath,
                            StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch
                {
                    // Нет доступа — не наш.
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Второй запуск при занятом мьютексе: если окно прежнего экземпляра (наш же exe)
    /// дважды подряд не ответило на WM_NULL за 3 с — он завис. Закрываем его и
    /// возвращаем игры, которые его сторож записал в logs\sessions.txt.
    /// </summary>
    private static (int Pid, System.Collections.Generic.List<AttachedGame> Games)? RescueHungInstance()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            foreach (var other in Process.GetProcessesByName(self.ProcessName))
            {
                using (other)
                {
                    if (other.Id == self.Id) continue;
                    string? path;
                    try { path = other.MainModule?.FileName; }
                    catch { continue; }
                    if (!string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;

                    // Идёт запуск: до главного цикла UI-поток сообщения не прокачивает.
                    // Если запуск завис, его перезапустит собственный сторож (через 90 с).
                    try { if (DateTime.Now - other.StartTime < TimeSpan.FromSeconds(90)) continue; }
                    catch { continue; }

                    var hwnd = Win32.FindTopLevelWindow(other.Id);
                    if (hwnd == IntPtr.Zero) continue;          // окна ещё нет — проверить нечем
                    if (Win32.Responds(hwnd, 3000) || Win32.Responds(hwnd, 3000)) continue;

                    var games = SessionRegistry.ReadSessionsFile(other.Id, TimeSpan.FromMinutes(30));
                    AppLog.Warn($"Прежний экземпляр (PID {other.Id}) не отвечает — закрываем его " +
                                $"и запускаемся вместо него (игр подхватывается: {games.Count}).");
                    other.Kill();
                    other.WaitForExit(10_000);
                    return (other.Id, games);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось проверить прежний экземпляр", ex);
        }
        return null;
    }

    private static class Win32
    {
        /// <summary>
        /// Окно Avalonia этого процесса (класс «Avalonia-…» — окна верхнего уровня,
        /// они живут на UI-потоке). Другие окна процесса не годятся: скрытое окно
        /// SystemEvents и служебное окно композиции обслуживают свои потоки.
        /// </summary>
        public static IntPtr FindTopLevelWindow(int pid)
        {
            var found = IntPtr.Zero;
            var cls = new System.Text.StringBuilder(64);
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var owner);
                if (owner != pid) return true;
                cls.Clear();
                if (GetClassNameW(h, cls, 64) > 0 && cls.ToString().StartsWith("Avalonia-", StringComparison.Ordinal))
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder name, int max);

        public static bool Responds(IntPtr hwnd, uint timeoutMs) =>
            SendMessageTimeoutW(hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero,
                0x0002 /* SMTO_ABORTIFHUNG */ | 0x0001 /* SMTO_BLOCK */, timeoutMs, out _) != IntPtr.Zero;

        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeoutMs, out IntPtr result);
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
                // Без запасного DirectComposition: у него известно тихое зависание отрисовки
                // на 100% CPU (Avalonia #16750). Обычный путь на Windows 10/11 — WinUI,
                // запасной — RedirectionSurface.
                CompositionMode = new[] { Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface },
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont();
}
