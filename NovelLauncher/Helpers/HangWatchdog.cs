using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Avalonia.Threading;

namespace NovelLauncher.Helpers;

/// <summary>
/// Сторож зависаний интерфейса — отдельный поток, не зависящий от UI-потока.
///
/// Зачем. После сна ноутбука поток отрисовки Avalonia может застрять внутри
/// видеодрайвера, не выбросив ни одного исключения, а UI-поток — бессрочно ждать
/// его: окно намертво, одно ядро занято, в логе пусто. RenderWatchdog такое не
/// видит (он считает только ошибки отрисовки), а прежний перезапуск сам шёл через
/// зависший UI-поток. Здесь всё делается без UI-потока.
///
/// Как.
///  - «Бодрствующие» часы: считаем время работы, но паузу сна потока сторожа
///    больше 5 с (сон ноутбука, заморозка) не считаем — сон не принимается за зависание.
///  - Пульс: раз в 2 с ставим в очередь UI-потока пустую задачу (приоритет Normal —
///    как у продолжений await). Не вернулась за 10 с — сразу записываем время идущих
///    игр в БД и пишем в лог, какие потоки грузят процессор.
///  - Окно проверяем сообщением WM_NULL с таймаутом: так видно, что UI-поток
///    не обрабатывает сообщения вовсе, а не просто занят.
///  - Пульс опаздывает 30 с (45 с — вскоре после сна или запуска) и окно дважды
///    не ответило — перезапуск: время игр в БД, новый экземпляр с теми же играми
///    и состоянием окна, этот процесс — TerminateProcess (обычное завершение
///    само может повиснуть на ожидании потока отрисовки).
///  - Поток отрисовки сам по себе: раз в 5 с смотрим, сколько процессора он съел.
///    Занят на 90% ядра 45 с подряд, а UI-поток при этом простаивает — отрисовка
///    застряла (после сна ноутбука так бывает и при живом интерфейсе: окно не
///    перерисовывается, ядро занято, ошибок в логе нет). Замеряем, где именно он
///    крутится (ThreadProbe), и перезапускаемся так же, как при зависании.
///  - Подряд не больше 3 перезапусков за 30 минут; если зависание связано с
///    видеокартой и повторяется — новый экземпляр рисует процессором.
///  - logs\sessions.txt всегда отражает идущие игры: если процесс умрёт без
///    штатного перезапуска, следующий запуск подхватит их учёт.
/// Сторож никогда не ждёт без таймаута, в аварии не создаёт потоков и не трогает
/// Dispatcher.UIThread сам: диспетчер передаётся явно (AttachDispatcher).
/// </summary>
public static class HangWatchdog
{
    private const long TickMs = 1000;
    private const long GapMs = 5000;                 // сон потока сторожа дольше — сон/заморозка, не зависание
    private const long BeatEveryMs = 2000;
    private const long ProbeEveryMs = 5000;
    private const long WarnLateMs = 10_000;
    private const long RestartLateMs = 30_000;
    private const long RestartLateCautiousMs = 45_000; // вскоре после сна или запуска
    private const long CautiousWindowMs = 120_000;
    private const long StartupNoBeatMs = 90_000;
    private const long ExitHangMs = 15_000;           // завис во время выхода — просто завершаемся
    private const long ExternalCallMaxMs = 5 * 60_000;
    private const int MaxRestartsInChain = 3;
    private static readonly TimeSpan ChainWindow = TimeSpan.FromMinutes(30);

    // Зацикленный поток отрисовки: 10 замеров через 5 с — окно 45 с.
    private const long SpinSampleMs = 5000;
    private const int SpinSamples = 10;
    private const double SpinLoad = 0.9;             // средняя доля ядра за всё окно
    private const double SpinSegmentLoad = 0.75;     // и в каждой его трети: нагрузка непрерывна
    private const double SpinUiMaxLoad = 0.25;       // UI-поток занят — это он рисует что-то тяжёлое
    private const long SpinQuietMs = 30 * 60_000;    // перезапуск не вышел — не повторять каждые 5 с
    private const int RenderLookupTries = 6;

    private static long _awakeMs;
    private static Thread? _thread;
    private static Dispatcher? _dispatcher;
    private static IntPtr _hwnd;
    private static int _uiThreadId;

    private static int _beatOutstanding;
    private static long _beatPostedAt;
    private static long _lastBeatAt = -1;
    private static long _lastGapAt = long.MinValue / 2;
    private static long _gapToReport = -1;           // была пауза — сообщить, когда UI ответит
    private static bool _gapSinceFileWrite;
    private static int _fileVersion = -1;

    private static Episode? _episode;
    private static string? _pendingRequest;
    private static int _recovering;
    private static int _externalCalls;
    private static long _externalSince;
    private static volatile bool _exiting;
    private static long _exitSince;
    private static WindowSnapshot? _snapshot;
    private static (long Start, long End, string Name)[] _modules = Array.Empty<(long, long, string)>();

    // Потоки отрисовки Avalonia и замеры их процессорного времени — только на потоке сторожа.
    private static IntPtr _uiThreadHandle;
    private static readonly List<RenderThread> RenderThreads = new();
    private static int _renderLookups;
    private static long _renderLookupAt = long.MinValue / 2;
    private static long _spinSampledAt = long.MinValue / 2;
    private static long _spinQuietUntil = long.MinValue / 2;

    /// <summary>Сколько миллисекунд процесс «бодрствовал» с запуска сторожа (без сна). Из любого потока.</summary>
    public static long AwakeMs => Interlocked.Read(ref _awakeMs);

    /// <summary>Идёт аварийный перезапуск: ViewModel больше не пишет время игр (его пишет сторож).</summary>
    public static volatile bool RecoveryInProgress;

    /// <summary>Состояние окна для перезапуска; снимается на UI-потоке при каждом пульсе.</summary>
    public sealed record WindowSnapshot(StartWindowState State, StartWindowState RestoreTo, WindowBounds? Bounds);

    /// <summary>Источник снимка окна (MainWindow). Вызывается только на UI-потоке.</summary>
    public static Func<WindowSnapshot>? SnapshotProvider { get; set; }

    private sealed class Episode
    {
        public required long Since;
        public Dictionary<int, ThreadTimes> Baseline = new();
        public long BaselineAt;
        public bool Warned;
        public bool StarvedLogged;
        public long LastProbe = long.MinValue / 2;
        public readonly List<long> ProbeFailures = new();
        public bool GpuRelated;
        public string? Report;   // снимок потоков с WRN — его же пишем при перезапуске
        public int ProbeThreadId; // где смотреть перед перезапуском: самый занятой поток или сам UI
    }

    private readonly record struct ThreadTimes(TimeSpan User, TimeSpan Kernel);

    /// <summary>Замер: часы (мс) и накопленное процессорное время потока отрисовки и UI-потока (по 100 нс).</summary>
    private readonly record struct SpinSample(long Wall, long User, long Kernel, long Ui);

    private sealed class RenderThread
    {
        public required int Id;
        public required IntPtr Handle;
        public required string Name;
        public readonly List<SpinSample> Samples = new();
    }

    /// <summary>Запуск — из Program.Main, на будущем UI-потоке (его id запоминаем).</summary>
    public static void Start()
    {
        if (_thread is not null) return;
        _uiThreadId = (int)GetCurrentThreadId();
        // Заранее связываем все P/Invoke и создаём поток записи в БД: в аварии
        // загрузка DLL или старт потока могут упереться в блокировку загрузчика.
        try
        {
            Marshal.PrelinkAll(typeof(HangWatchdog));
            _ = SnapshotThreads();
            RefreshModules();
            _uiThreadHandle = OpenThread(ThreadQueryLimitedInformation, false, (uint)_uiThreadId);
        }
        catch
        {
            // Диагностика станет беднее, но сторож работает.
        }
        SessionRegistry.StartWorker();
        _thread = new Thread(Run) { IsBackground = true, Name = "NL.Watchdog", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Диспетчер UI-потока — из App.OnFrameworkInitializationCompleted.</summary>
    public static void AttachDispatcher(Dispatcher dispatcher) => _dispatcher = dispatcher;

    /// <summary>Хэндл главного окна — для проверки WM_NULL и состояния окна.</summary>
    public static void SetMainWindow(IntPtr hwnd) => _hwnd = hwnd;

    /// <summary>Перезапуск по другой причине (ошибки отрисовки). Из любого потока.</summary>
    public static void RequestRecovery(string reason) => Interlocked.CompareExchange(ref _pendingRequest, reason, null);

    /// <summary>
    /// Начался настоящий выход: перезапускать больше нельзя. Если же выход сам
    /// зависнет (окна закрываются с ожиданием потока отрисовки), через 15 с
    /// записываем время игр и завершаем процесс.
    /// </summary>
    public static void BeginExit()
    {
        if (_exiting) return;
        _exitSince = AwakeMs;
        _exiting = true;
    }

    /// <summary>
    /// UI-поток занят законно и надолго (запуск игры через ShellExecute может
    /// показать запрос UAC): пока длится — не перезапускаем, до 5 минут.
    /// </summary>
    public static IDisposable ExternalCall()
    {
        if (Interlocked.Increment(ref _externalCalls) == 1) _externalSince = AwakeMs;
        return new ExternalCallScope();
    }

    private sealed class ExternalCallScope : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Decrement(ref _externalCalls);
        }
    }

    // ------------------------------------------------------------------ цикл

    private static void Run()
    {
        var prevEnd = Environment.TickCount64;
        var failures = 0;
        while (true)
        {
            Thread.Sleep((int)TickMs);
            var start = Environment.TickCount64;
            try
            {
                // Пауза — только сон самого потока: время работы прошлого тика
                // (запись в БД, лог, проба окна) — это бодрствование, не сон.
                Tick(start - prevEnd);
                failures = 0;
            }
            catch (Exception ex)
            {
                if (++failures == 1) AppLog.Warn("Сторож зависаний: ошибка", ex);
            }
            var end = Environment.TickCount64;
            // Предел — на случай, если крышку закрыли прямо во время работы тика.
            Interlocked.Add(ref _awakeMs, Math.Min(end - start, 10_000));
            prevEnd = end;
        }
    }

    private static void Tick(long dT)
    {
        if (dT > GapMs) OnGap(dT);
        Interlocked.Add(ref _awakeMs, Math.Min(dT, 2000));
        var now = AwakeMs;

        SessionRegistry.PollExits();
        if (Volatile.Read(ref _recovering) != 0) return;
        UpdateSessionsFileIfChanged();

        if (_exiting)
        {
            if (Volatile.Read(ref _beatOutstanding) == 1 && now - Math.Max(_beatPostedAt, _exitSince) >= ExitHangMs)
            {
                var sessions = SessionRegistry.Snapshot();
                var saved = SessionRegistry.Persist(sessions);
                AppLog.Warn($"Выход завис больше {ExitHangMs / 1000} с — завершаем процесс принудительно" +
                            $"{(sessions.Count > 0 ? $" (время игр {(saved ? "записано" : "НЕ записано")})" : string.Empty)}.");
                Terminate(0);
            }
            PostBeatIfDue(now);
            return;
        }

        var shuttingDown = GetSystemMetrics(SmShuttingDown) != 0; // Windows завершает сеанс

        if (Interlocked.Exchange(ref _pendingRequest, null) is { } reason)
        {
            if (!shuttingDown) Recover(reason, uiAlive: true, gpuRelated: true, details: null);
            return;
        }

        if (_dispatcher is null || _lastBeatAt < 0)
        {
            PostBeatIfDue(now);
            // Ни одного пульса: UI так и не начал работать после запуска. В режиме
            // видеокарты это почти наверняка она (инициализация ANGLE/композиции).
            if (now >= StartupNoBeatMs && !shuttingDown)
                Recover("startup", uiAlive: false, gpuRelated: !StartupOptions.Current.SoftwareRendering,
                    details: $"Интерфейс не ответил ни разу за {StartupNoBeatMs / 1000} с после запуска.");
            return;
        }

        PostBeatIfDue(now);

        if (CheckRenderSpin(now, shuttingDown)) return;

        var late = Volatile.Read(ref _beatOutstanding) == 1 ? now - _beatPostedAt : 0;
        if (late < 5000)
        {
            if (_episode is { Warned: true } ep)
                AppLog.Info($"Интерфейс снова отвечает (не отвечал {(now - ep.Since) / 1000.0:0.#} с).");
            _episode = null;
            return;
        }

        var e = _episode;
        if (e is null)
        {
            e = _episode = new Episode { Since = _beatPostedAt, BaselineAt = now };
            try
            {
                RefreshModules();
                e.Baseline = SnapshotThreads();
            }
            catch
            {
                // Без базы — без процентов по потокам, остальное работает.
            }
        }

        if (now - e.LastProbe >= ProbeEveryMs)
        {
            e.LastProbe = now;
            if (!ProbeWindow()) e.ProbeFailures.Add(now);
        }
        var recentFailures = e.ProbeFailures.Count(f => now - f <= 15_000);

        if (late >= WarnLateMs && !e.Warned)
        {
            e.Warned = true;
            // Сначала то, что важнее всего сохранить, — пользователь может убить
            // процесс, не дождавшись перезапуска. Диагностика — потом.
            var sessions = SessionRegistry.Snapshot();
            var saved = SessionRegistry.Persist(sessions);
            SessionRegistry.WriteSessionsFile(sessions.Where(s => !s.Exited).Select(s => s.ToAttached(saved)));
            _fileVersion = SessionRegistry.Version;
            e.Report = SafeDescribe(e, now, late, recentFailures);
            AppLog.Write("WRN", "Hang", e.Report + GamesText(sessions, saved), null, key: "Hang|" + now);
        }

        if (late >= 120_000 && recentFailures == 0 && !e.StarvedLogged)
        {
            // Окно отвечает, а задачи диспетчера не выполняются: странно, но не зависание
            // в чистом виде. Пока только в лог — данных о таком случае ещё нет.
            e.StarvedLogged = true;
            AppLog.Warn($"Диспетчер интерфейса не выполняет задачи {late / 1000} с, хотя окно отвечает на сообщения.");
        }

        var cautious = now - _lastGapAt < CautiousWindowMs || now < CautiousWindowMs;
        var threshold = cautious ? RestartLateCautiousMs : RestartLateMs;
        if (late < threshold || recentFailures < 2) return;

        if (Debugger.IsAttached) return; // остановились на точке останова — это не зависание
        if (shuttingDown) return;
        if (Volatile.Read(ref _externalCalls) > 0 && now - _externalSince < ExternalCallMaxMs) return;

#if DEBUG
        // Последнее перед перезапуском: где стоит (или крутится) виновный поток.
        var probed = e.ProbeThreadId != 0 ? e.ProbeThreadId : _uiThreadId;
        var probe = ThreadProbe.Run(probed);
        var probeSuffix = probe is not null
            ? $" Замер потока #{probed}{(probed == _uiThreadId ? " «UI»" : string.Empty)}: {probe}."
            : string.Empty;
#else
        var probeSuffix = string.Empty;
#endif
        Recover("ui-hang", uiAlive: false, gpuRelated: e.GpuRelated,
            details: $"Интерфейс не отвечает {late / 1000} с (окно не ответило {recentFailures} раз за 15 с). " +
                     (e.Report is not null ? "Снимок на 10-й секунде: " + e.Report : string.Empty) +
                     probeSuffix);
    }

    // ------------------------------------------------------------------ зацикленная отрисовка

    /// <summary>
    /// Поток отрисовки занят почти на всё ядро 45 с подряд, а UI-поток простаивает —
    /// отрисовка застряла. true — перезапуск начат (или не удался и отложен).
    /// </summary>
    private static bool CheckRenderSpin(long now, bool shuttingDown)
    {
        var wall = Environment.TickCount64;
        if (wall - _spinSampledAt < SpinSampleMs) return false;
        _spinSampledAt = wall;
        if (now < _spinQuietUntil) return false;

        if (RenderThreads.Count == 0)
        {
            FindRenderThreads(now);
            if (RenderThreads.Count == 0) return false;
        }

        if (!TryThreadCpu(_uiThreadHandle, out var uiUser, out var uiKernel)) return false;
        var ui = uiUser + uiKernel;

        for (var i = RenderThreads.Count - 1; i >= 0; i--)
        {
            var t = RenderThreads[i];
            if (!TryThreadCpu(t.Handle, out var user, out var kernel))
            {
                // Поток завершился (Avalonia пересоздала отрисовку) — ищем заново.
                CloseHandle(t.Handle);
                RenderThreads.RemoveAt(i);
                _renderLookups = 0;
                continue;
            }

            var samples = t.Samples;
            // Сторож сам долго не получал время — такой отрезок не показатель.
            if (samples.Count > 0 && wall - samples[^1].Wall > SpinSampleMs * 3) samples.Clear();
            samples.Add(new SpinSample(wall, user, kernel, ui));
            if (samples.Count > SpinSamples) samples.RemoveAt(0);
            if (samples.Count < SpinSamples) continue;

            var first = samples[0];
            var last = samples[^1];
            var span = (last.Wall - first.Wall) * 10_000.0; // мс -> 100 нс
            var userLoad = (last.User - first.User) / span;
            var kernelLoad = (last.Kernel - first.Kernel) / span;
            var uiLoad = (last.Ui - first.Ui) / span;
            if (userLoad + kernelLoad < SpinLoad || uiLoad > SpinUiMaxLoad) continue;

            var steady = true;
            var third = (SpinSamples - 1) / 3;
            for (var s = 0; s < 3 && steady; s++)
            {
                var a = samples[s * third];
                var b = samples[(s + 1) * third];
                steady = (b.User + b.Kernel - a.User - a.Kernel) / ((b.Wall - a.Wall) * 10_000.0) >= SpinSegmentLoad;
            }
            if (!steady) continue;

            if (Debugger.IsAttached || shuttingDown) return false;

            _spinQuietUntil = now + SpinQuietMs;
            foreach (var r in RenderThreads) r.Samples.Clear();

            var uiLate = Volatile.Read(ref _beatOutstanding) == 1 ? now - _beatPostedAt : 0;
            var uiAlive = uiLate < 5000;
            var details = new StringBuilder()
                .Append($"Поток отрисовки #{t.Id} «{t.Name}» занят на {(userLoad + kernelLoad) * 100:0}% ядра ")
                .Append($"уже {(last.Wall - first.Wall) / 1000} с (user {userLoad * 100:0}% + ядро {kernelLoad * 100:0}%), ")
                .Append($"UI-поток — {uiLoad * 100:0}%; ")
                .Append(uiAlive ? "интерфейс отвечает" : $"интерфейс не отвечает {uiLate / 1000} с")
                .Append(ProbeWindow() ? ", окно отвечает на сообщения" : ", окно не отвечает на сообщения");
            if (now - _lastGapAt < 10 * 60_000) details.Append($", после паузы/сна прошло {(now - _lastGapAt) / 1000} с");
            details.Append('.');
#if DEBUG
            if (ThreadProbe.Run(t.Id) is { } probe) details.Append(" Замер потока: ").Append(probe).Append('.');
#endif

            Recover("render-spin", uiAlive, gpuRelated: true, details.ToString());
            return true;
        }
        return false;
    }

    /// <summary>
    /// Потоки отрисовки Avalonia — по именам, которые она им даёт. При отрисовке
    /// процессором таких потоков нет: несколько попыток — и больше не ищем.
    /// </summary>
    private static void FindRenderThreads(long now)
    {
        if (_renderLookups >= RenderLookupTries || now - _renderLookupAt < 60_000) return;
        _renderLookups++;
        _renderLookupAt = now;
        try
        {
            foreach (var id in SnapshotThreads().Keys)
            {
                if (id == _uiThreadId) continue;
                var name = ThreadName(id);
                if (name is not ("DwmRenderTimerLoop" or "DxgiRenderTimerLoop" or "RenderTimerLoop")) continue;
                var handle = OpenThread(ThreadQueryLimitedInformation, false, (uint)id);
                if (handle != IntPtr.Zero)
                    RenderThreads.Add(new RenderThread { Id = id, Handle = handle, Name = name });
            }
        }
        catch
        {
            // Не нашли — без этой проверки; остальной сторож работает.
        }
    }

    /// <summary>Процессорное время потока в единицах по 100 нс. false — потока больше нет.</summary>
    private static bool TryThreadCpu(IntPtr handle, out long user, out long kernel)
    {
        user = kernel = 0;
        return handle != IntPtr.Zero && GetThreadTimes(handle, out _, out _, out kernel, out user);
    }

    private static void PostBeatIfDue(long now)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null) return;
        if (Volatile.Read(ref _beatOutstanding) == 1) return;
        if (_lastBeatAt >= 0 && now - _lastBeatAt < BeatEveryMs) return;
        Interlocked.Exchange(ref _beatOutstanding, 1);
        _beatPostedAt = now;
        // Post берёт внутренний лок диспетчера — ставим из пула, чтобы сторож
        // не мог застрять на нём сам. Застрявший Post тоже даст опоздание пульса.
        ThreadPool.UnsafeQueueUserWorkItem(static d =>
        {
            try { d.Post(Beat, DispatcherPriority.Normal); }
            catch { /* диспетчер завершён — пульс так и останется в полёте */ }
        }, dispatcher, preferLocal: false);
    }

    /// <summary>Выполняется на UI-потоке.</summary>
    private static void Beat()
    {
        var now = AwakeMs;
        if (_gapToReport >= 0)
        {
            AppLog.Info($"После паузы интерфейс ответил через {(now - _gapToReport) / 1000.0:0.#} с.");
            _gapToReport = -1;
        }
        try
        {
            if (SnapshotProvider?.Invoke() is { } snapshot) _snapshot = snapshot;
        }
        catch
        {
            // Снимок окна — не главное.
        }
        Volatile.Write(ref _lastBeatAt, now);
        Volatile.Write(ref _beatOutstanding, 0);
    }

    private static void OnGap(long dT)
    {
        var now = AwakeMs;
        _lastGapAt = now;
        _gapSinceFileWrite = true;
        // Отсчёт опоздания пульса начинается заново: время сна — не зависание.
        _beatPostedAt = now;
        foreach (var r in RenderThreads) r.Samples.Clear();
        if (_episode is not null)
        {
            _episode.Since = now;
            _episode.ProbeFailures.Clear();
        }
        if (dT >= 30_000)
        {
            _gapToReport = now;
            AppLog.Info($"Пауза {dT / 1000} с (сон или заморозка процесса).");
        }
    }

    /// <summary>
    /// logs\sessions.txt — по каждому изменению реестра и после сна: отметка времени
    /// считается по «бодрствующим» часам, так что сон в неё не попадает.
    /// </summary>
    private static void UpdateSessionsFileIfChanged()
    {
        var version = SessionRegistry.Version;
        if (version == _fileVersion && !_gapSinceFileWrite) return;
        _fileVersion = version;
        _gapSinceFileWrite = false;
        SessionRegistry.WriteSessionsFile(SessionRegistry.Snapshot()
            .Where(s => !s.Exited).Select(s => s.ToAttached(persisted: false)));
    }

    // ------------------------------------------------------------------ восстановление

    private static void Recover(string reason, bool uiAlive, bool gpuRelated, string? details)
    {
        if (Interlocked.Exchange(ref _recovering, 1) != 0) return;
        RecoveryInProgress = true;

        var options = StartupOptions.Current;
        var chainActive = options.RecoveredAtUtc is { } at && DateTime.UtcNow - at < ChainWindow;
        var count = chainActive ? options.RecoveryCount : 0;

        var sessions = SessionRegistry.Snapshot();
        var saved = SessionRegistry.Persist(sessions);
        var games = sessions.Select(s => s.ToAttached(saved)).ToList();
        // Игры, полученные при запуске, но ещё не подхваченные (завис на старте):
        // передаём дальше с исходной отметкой — в БД лежит значение на тот момент.
        var known = sessions.Select(s => s.GameId).ToHashSet();
        games.AddRange(options.AttachedGames.Where(g => !known.Contains(g.GameId)));

        var log = new StringBuilder($"Перезапуск ({ReasonText(reason)}).");
        if (details is not null) log.Append(' ').Append(details);
        log.Append(GamesText(sessions, saved));

        // Ошибки отрисовки продолжаются и при отрисовке процессором — дело не в видеодрайвере.
        var stopChain = count >= MaxRestartsInChain
                        || (reason == "render-errors" && options.SoftwareRendering && chainActive);
        if (stopChain)
        {
            log.Append($" Перезапусков подряд: {count} — больше не перезапускаемся.");
            if (uiAlive)
            {
                AppLog.Write("WRN", "Recovery", log + " Интерфейс работает — продолжаем как есть.", null, key: "Recovery|" + AwakeMs);
                RecoveryInProgress = false;
                // Сторож зависаний продолжает работать; RenderWatchdog не перевзводим —
                // повторного запроса из-за ошибок отрисовки не будет.
                Volatile.Write(ref _recovering, 0);
                return;
            }
            SessionRegistry.WriteSessionsFile(sessions.Where(s => !s.Exited).Select(s => s.ToAttached(saved)));
            AppLog.Write("WRN", "Recovery", log + " Завершаем зависший процесс.", null, key: "Recovery|" + AwakeMs);
            Terminate(4);
            return;
        }

        var software = options.SoftwareRendering
                       || (gpuRelated && count >= 1)
                       || StartupOptions.ReadSoftwareRenderingSetting();

        var (state, restoreTo, bounds) = CurrentWindowState();
        var exe = Environment.ProcessPath;
        int? newPid = null;
        if (exe is not null)
        {
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory,
                };
                foreach (var arg in StartupOptions.RecoveryArgs(Environment.ProcessId, software, state,
                             restoreTo, bounds, games, count + 1, reason))
                    psi.ArgumentList.Add(arg);
                using var p = Process.Start(psi);
                newPid = p?.Id;
            }
            catch (Exception ex)
            {
                log.Append(" Не удалось запустить новый экземпляр: ").Append(AppLog.Describe(ex)).Append('.');
            }
        }

        if (newPid is null)
        {
            if (uiAlive)
            {
                AppLog.Write("WRN", "Recovery", log + " Продолжаем как есть.", null, key: "Recovery|" + AwakeMs);
                RecoveryInProgress = false;
                Volatile.Write(ref _recovering, 0);
                RenderWatchdog.Rearm();
                return;
            }
            SessionRegistry.WriteSessionsFile(sessions.Where(s => !s.Exited).Select(s => s.ToAttached(saved)));
            AppLog.Write("WRN", "Recovery", log + " Завершаем зависший процесс.", null, key: "Recovery|" + AwakeMs);
            Terminate(4);
            return;
        }

        log.Append($" Новый экземпляр PID {newPid}: отрисовка {(software ? "процессором" : "видеокартой")}, " +
                   $"окно {state}, перезапуск {count + 1} подряд. Этот процесс завершается.");
        AppLog.Write("WRN", "Recovery", log.ToString(), null, key: "Recovery|" + AwakeMs);
        Terminate(3);
    }

    private static string ReasonText(string reason) => reason switch
    {
        "ui-hang" => "интерфейс завис",
        "render-errors" => "отрисовка не восстанавливается",
        "render-spin" => "поток отрисовки зациклился",
        "startup" => "интерфейс не запустился",
        _ => reason,
    };

    private static string GamesText(List<SessionRegistry.Session> sessions, bool saved)
    {
        if (sessions.Count == 0) return string.Empty;
        var sb = new StringBuilder(" Игры: ");
        sb.AppendJoin(", ", sessions.Select(s =>
            $"«{s.Title}» (PID {s.ProcessId}{(s.Exited ? ", закрылась" : string.Empty)}) {s.Seconds} с"));
        sb.Append(saved ? " — записано в БД." : " — в БД НЕ записано (база занята).");
        return sb.ToString();
    }

    /// <summary>
    /// Состояние окна без UI-потока: из Win32 плюс последний снимок с UI-потока.
    /// У зависшего окна Windows показывает «призрака» (класс Ghost) — учитываем и его.
    /// Окна ещё нет (завис при запуске) — то состояние, с которым запускались.
    /// </summary>
    private static (StartWindowState State, StartWindowState RestoreTo, WindowBounds? Bounds) CurrentWindowState()
    {
        var snapshot = _snapshot;
        var hwnd = _hwnd;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            if (snapshot is not null) return (snapshot.State, snapshot.RestoreTo, snapshot.Bounds);
            var o = StartupOptions.Current;
            return (o.Window, o.RestoreTo, o.NormalBounds);
        }

        var ghost = Ghost.Of(hwnd);
        var restoreTo = snapshot?.RestoreTo ?? StartWindowState.Maximized;
        StartWindowState state =
            !(IsWindowVisible(hwnd) || ghost != IntPtr.Zero) ? StartWindowState.Hidden
            : IsIconic(hwnd) || (ghost != IntPtr.Zero && IsIconic(ghost)) ? StartWindowState.Minimized
            : IsZoomed(hwnd) ? StartWindowState.Maximized
            : StartWindowState.Normal;

        // Окно было открыто, но пользователь не в нём (поверх, скорее всего, игра):
        // новый экземпляр стартует свёрнутым, чтобы не выдернуть из игры.
        var fg = GetForegroundWindow();
        var userOnIt = fg == hwnd || (fg != IntPtr.Zero && (fg == ghost || Ghost.HungOf(fg) == hwnd));
        if (state is StartWindowState.Normal or StartWindowState.Maximized && !userOnIt)
        {
            restoreTo = state;
            state = StartWindowState.Minimized;
        }
        return (state, restoreTo, snapshot?.Bounds);
    }

    private static void Terminate(uint code)
    {
        try { TerminateProcess(GetCurrentProcess(), code); }
        catch { Environment.FailFast("NovelLauncher: аварийное завершение после зависания"); }
    }

    // ------------------------------------------------------------------ диагностика

    private static bool ProbeWindow()
    {
        var hwnd = _hwnd;
        if (hwnd == IntPtr.Zero) return false;
        return SendMessageTimeoutW(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero,
                   SmtoAbortIfHung | SmtoBlock, 1000, out _) != IntPtr.Zero;
    }

    private static string SafeDescribe(Episode e, long now, long late, int probeFailures)
    {
        try
        {
            return Describe(e, now, late, probeFailures);
        }
        catch (Exception ex)
        {
            return $"Интерфейс не отвечает {late / 1000} с (окно не ответило {probeFailures} раз). " +
                   $"Снимок потоков не удался: {AppLog.Describe(ex)}.";
        }
    }

    private static string Describe(Episode e, long now, long late, int probeFailures)
    {
        var current = SnapshotThreads();
        var span = Math.Max(1, now - e.BaselineAt) / 1000.0;
        var rows = current
            .Select(kv =>
            {
                var before = e.Baseline.TryGetValue(kv.Key, out var b) ? b : default;
                return (Id: kv.Key,
                        User: (kv.Value.User - before.User).TotalSeconds / span,
                        Kernel: (kv.Value.Kernel - before.Kernel).TotalSeconds / span);
            })
            .OrderByDescending(r => r.User + r.Kernel)
            .ToList();

        var ui = rows.FirstOrDefault(r => r.Id == _uiThreadId);
        var uiLoad = ui.User + ui.Kernel;
        var sb = new StringBuilder();
        sb.Append($"Интерфейс не отвечает {late / 1000} с (окно: {(probeFailures > 0 ? $"не отвечает на сообщения, {probeFailures} раз" : "отвечает на сообщения")}");
        if (now - _lastGapAt < 10 * 60_000) sb.Append($", после паузы/сна прошло {(now - _lastGapAt) / 1000} с");
        sb.Append($"). Отрисовка: {(StartupOptions.Current.SoftwareRendering ? "процессор" : "видеокарта")}.");
        sb.Append($" Потоки за {span:0.#} с (user+ядро, доля ядра):");

        var gpu = false;
        foreach (var r in rows.Take(6))
        {
            var name = ThreadName(r.Id);
            var module = StartModule(r.Id);
            var isUi = r.Id == _uiThreadId;
            sb.Append($" #{r.Id}");
            if (isUi) sb.Append(" «UI»");
            else if (!string.IsNullOrEmpty(name)) sb.Append($" «{name}»");
            if (!string.IsNullOrEmpty(module)) sb.Append($" [{module}]");
            sb.Append($" {r.User * 100:0}%+{r.Kernel * 100:0}%;");
            if (!isUi && r.User + r.Kernel >= 0.3 && LooksGpu(name, module)) gpu = true;
        }
        if (rows.IndexOf(ui) is < 0 or >= 6)
            sb.Append($" UI-поток #{_uiThreadId}: {ui.User * 100:0}%+{ui.Kernel * 100:0}%.");

        // Перед перезапуском посмотрим, где крутится самый занятой поток; никто не занят —
        // где стоит сам UI-поток.
        var busiest = rows.FirstOrDefault(r => r.Id != _uiThreadId);
        e.ProbeThreadId = busiest.User + busiest.Kernel >= 0.5 ? busiest.Id : _uiThreadId;

        e.GpuRelated = uiLoad < 0.1 && gpu;
        var kind = uiLoad >= 0.5 ? "UI-поток крутится сам"
            : e.GpuRelated ? "UI ждёт застрявшую отрисовку/видеодрайвер"
            : "UI-поток ждёт чего-то";
        sb.Append($" Похоже на: {kind}.");
        try
        {
            using var p = Process.GetCurrentProcess();
            sb.Append($" Память {p.PrivateMemorySize64 / (1024 * 1024)} МБ, потоков {current.Count}.");
        }
        catch
        {
            // Не главное.
        }
        return sb.ToString();
    }

    private static bool LooksGpu(string? name, string? module)
    {
        var n = (name ?? string.Empty).ToLowerInvariant();
        var m = (module ?? string.Empty).ToLowerInvariant();
        return n.Contains("render") || n.Contains("dwm") || n.Contains("composit")
               || m.Contains("d3d") || m.Contains("dxgi") || m.Contains("gles") || m.Contains("egl")
               || m.StartsWith("amd") || m.StartsWith("ati") || m.StartsWith("nvwgf") || m.StartsWith("nvogl")
               || m.StartsWith("igd") || m.Contains("dcomp") || m.Contains("opengl");
    }

    private static Dictionary<int, ThreadTimes> SnapshotThreads()
    {
        var result = new Dictionary<int, ThreadTimes>();
        using var p = Process.GetCurrentProcess();
        foreach (ProcessThread t in p.Threads)
        {
            try { result[t.Id] = new ThreadTimes(t.UserProcessorTime, t.PrivilegedProcessorTime); }
            catch { /* поток успел завершиться */ }
            finally { t.Dispose(); }
        }
        return result;
    }

    /// <summary>Диапазоны загруженных модулей — чтобы назвать модуль по адресу без вызовов загрузчика.</summary>
    private static void RefreshModules()
    {
        using var p = Process.GetCurrentProcess();
        var list = new List<(long, long, string)>();
        foreach (ProcessModule m in p.Modules)
        {
            try
            {
                var start = m.BaseAddress.ToInt64();
                list.Add((start, start + m.ModuleMemorySize, m.ModuleName));
            }
            finally { m.Dispose(); }
        }
        _modules = list.ToArray();
    }

    /// <summary>Имя потока (GetThreadDescription): Avalonia и .NET подписывают свои потоки.</summary>
    private static string? ThreadName(int threadId)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return null;
        var handle = OpenThread(ThreadQueryLimitedInformation, false, (uint)threadId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            if (GetThreadDescription(handle, out var text) < 0 || text == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(text); }
            finally { LocalFree(text); }
        }
        catch { return null; }
        finally { CloseHandle(handle); }
    }

    /// <summary>Модуль, в котором начинается поток: у нативных потоков драйвера/ANGLE это и есть подсказка.</summary>
    private static string? StartModule(int threadId)
    {
        var handle = OpenThread(ThreadQueryInformation, false, (uint)threadId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            if (NtQueryInformationThread(handle, ThreadQuerySetWin32StartAddress, out var start,
                    IntPtr.Size, out _) != 0 || start == IntPtr.Zero)
                return null;
            var address = start.ToInt64();
            foreach (var (from, to, name) in _modules)
                if (address >= from && address < to) return name;
            return null;
        }
        catch { return null; }
        finally { CloseHandle(handle); }
    }

    // ------------------------------------------------------------------ Win32

    private const uint WmNull = 0x0000;
    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    private const int SmShuttingDown = 0x2000;
    private const uint ThreadQueryLimitedInformation = 0x0800;
    private const uint ThreadQueryInformation = 0x0040;
    private const int ThreadQuerySetWin32StartAddress = 9;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern int GetThreadDescription(IntPtr thread, out IntPtr description);
    [DllImport("kernel32.dll")] private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationThread(IntPtr thread, int infoClass, out IntPtr info, int length, out int returned);

    /// <summary>
    /// Окно-«призрак», которым Windows подменяет зависшее окно. Функции экспортируются
    /// user32 с Vista, но не документированы — отдельно и с защитой от их отсутствия.
    /// </summary>
    private static class Ghost
    {
        public static IntPtr Of(IntPtr hung)
        {
            try { return GhostWindowFromHungWindow(hung); }
            catch { return IntPtr.Zero; }
        }

        public static IntPtr HungOf(IntPtr ghost)
        {
            try { return HungWindowFromGhostWindow(ghost); }
            catch { return IntPtr.Zero; }
        }

        [DllImport("user32.dll")] private static extern IntPtr GhostWindowFromHungWindow(IntPtr hwndHung);
        [DllImport("user32.dll")] private static extern IntPtr HungWindowFromGhostWindow(IntPtr hwndGhost);
    }
}
