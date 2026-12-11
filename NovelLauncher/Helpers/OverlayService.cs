using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace NovelLauncher.Helpers;

/// <summary>
/// Инъекционный оверлей: подгружает overlay_xNN.dll в процесс игры через
/// помощник nl_inject_xNN.exe (битность помощника и DLL = битности цели —
/// для x86-игры адрес LoadLibraryW надо брать из x86-kernel32).
///
/// После инъекции DLL хукает IDXGISwapChain::Present и wglSwapBuffers
/// и рисует тост «Скриншот сохранён» прямо в кадре игры — виден и в
/// эксклюзивном fullscreen, где topmost-окно физически не отрисуется.
///
/// В играх на Ren'Py DLL ещё и перехватывает клавиши меню (по умолчанию Shift+Tab,
/// меняются в настройках — команда KEYS): по ним открывается меню оверлея (пропуск,
/// откат, галерея, консоль). Меню рисует сама игра — DLL загружает в неё агент
/// nl_agent.py из папки overlay.
///
/// Окно-компаньон лаунчера спрашивает агента о текущем выборе и переменных
/// игры командой AGENT (см. <see cref="Agent"/>), а пункт меню «Заметки и
/// подсказки» в игре взводит событие NL.COMPANION.&lt;pid&gt; — по нему лаунчер
/// открывает это окно (<see cref="CompanionRequested"/>).
///
/// Команды уходят по именованному pipe \\.\pipe\NL.OVL.&lt;pid&gt; ("SHOW").
/// Всё best-effort: любая ошибка = «оверлея нет», лаунчер и игра не
/// пострадают — используется Avalonia-тост ShotToastWindow как раньше.
/// </summary>
public static class OverlayService
{
    /// <summary>pid → оверлей заинжектен и pipe жив (предположительно).</summary>
    private static readonly ConcurrentDictionary<int, byte> _active = new();

    /// <summary>
    /// Pipe у DLL в одном экземпляре: два клиента сразу мешали бы друг другу
    /// (скриншот и опрос компаньона). Поэтому обмен идёт по одному.
    /// </summary>
    private static readonly object PipeLock = new();

    private sealed class Listener
    {
        public required EventWaitHandle Handle;
        public RegisteredWaitHandle? Wait;
    }

    /// <summary>pid → событие «игрок попросил окно-компаньон».</summary>
    private static readonly ConcurrentDictionary<int, Listener> _listeners = new();

    /// <summary>
    /// В игре выбран пункт меню «Заметки и подсказки» (pid игры).
    /// Вызывается из потока пула.
    /// </summary>
    public static event Action<int>? CompanionRequested;

    /// <summary>Папка с нативниками оверлея — overlay\ рядом с exe.</summary>
    private static string Dir => Path.Combine(PathHelper.BaseDirectory, "overlay");

    static OverlayService()
    {
        // Клавиши меню поменяли в настройках — сообщаем играм, которые уже идут.
        HotKeys.Changed += () =>
        {
            foreach (var pid in _active.Keys)
            {
                var target = pid;
                _ = Task.Run(() => SendKeys(target, 2));
            }
        };
    }

    /// <summary>Активен ли оверлей в процессе (инъекция прошла успешно).</summary>
    public static bool IsActive(int pid) => _active.ContainsKey(pid);

    /// <summary>Инъекция в фоне — не блокирует старт игры, ошибки глушит.</summary>
    public static void InjectAsync(int pid)
    {
        _ = Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows()) return;
            Listen(pid);
            InjectInternal(pid);
        });
    }

    public static void Untrack(int pid)
    {
        _active.TryRemove(pid, out _);
        if (_listeners.TryRemove(pid, out var listener))
        {
            listener.Wait?.Unregister(null);
            listener.Handle.Dispose();
        }
    }

    /// <summary>
    /// Создаёт событие NL.COMPANION.&lt;pid&gt; и ждёт его в пуле потоков: агент
    /// в игре взводит его, когда игрок выбирает «Заметки и подсказки».
    /// Пока событие не взведено, ожидание ничего не стоит.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void Listen(int pid)
    {
        if (_listeners.ContainsKey(pid)) return;
        try
        {
            var handle = new EventWaitHandle(false, EventResetMode.AutoReset, $"NL.COMPANION.{pid}");
            var listener = new Listener { Handle = handle };
            if (!_listeners.TryAdd(pid, listener))
            {
                handle.Dispose();
                return;
            }
            listener.Wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, timedOut) =>
            {
                if (!timedOut) CompanionRequested?.Invoke(pid);
            }, null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch
        {
            // Нет события — окно открывается кнопкой в лаунчере.
        }
    }

    /// <summary>
    /// Лаунчер перезапустился, а игра продолжает работать: оверлей уже сидит
    /// в её процессе. Если его pipe на месте — снова считаем оверлей активным
    /// (повторная инъекция не нужна).
    /// </summary>
    /// <returns>true — pipe оверлея найден, оверлей снова активен.</returns>
    public static bool Reattach(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var name = $"NL.OVL.{pid}";
            foreach (var pipe in Directory.EnumerateFiles(@"\\.\pipe\"))
            {
                if (Path.GetFileName(pipe).Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    _active[pid] = 1;
                    Listen(pid);
                    // Пока лаунчер был закрыт, клавиши меню могли поменять.
                    _ = Task.Run(() => SendKeys(pid, 2));
                    return true;
                }
            }
        }
        catch
        {
            // Не получилось перечислить pipe — считаем, что оверлея нет.
        }
        return false;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void InjectInternal(int pid)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var arch = IsWow64(pid) ? "x86" : "x64";
            var injectExe = Path.Combine(Dir, $"nl_inject_{arch}.exe");
            var dll = Path.Combine(Dir, $"overlay_{arch}.dll");
            var png = Path.Combine(Dir, "toast.png");
            if (!File.Exists(injectExe) || !File.Exists(dll) || !File.Exists(png))
                return;

            // Пауза: даём игре поднять рендер-пайплайн — в полумёртвый
            // процесс инъектить бессмысленно, а хук ставится и заранее.
            Thread.Sleep(1500);
            using (Process.GetProcessById(pid)) { } // бросит, если уже умер

            var psi = new ProcessStartInfo(injectExe, $"{pid} \"{dll}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p is null) return;
            if (!p.WaitForExit(16000) || p.ExitCode != 0) return;

            _active[pid] = 1;
            // Сообщаем клавиши меню (и заодно знакомим DLL с PID лаунчера через pipe).
            SendKeys(pid, 8);
        }
        catch { /* инъекция — best-effort */ }
    }

    /// <summary>
    /// KEYS: сообщает DLL клавиши меню — «KEYS код модификаторы» (1 Ctrl, 2 Alt, 4 Shift).
    /// Сразу после инъекции pipe может быть ещё не создан, поэтому несколько попыток.
    /// Оверлей прежней версии команды не знает и остаётся на Shift+Tab.
    /// </summary>
    private static void SendKeys(int pid, int attempts)
    {
        if (!OperatingSystem.IsWindows()) return;
        for (var i = 0; i < attempts && _active.ContainsKey(pid); i++)
        {
            var key = HotKeys.Menu;
            try
            {
                var reply = Exchange(pid, $"KEYS {key.Vk} {key.Mods}", 700, 3000, 64);
                if (reply != "OK" && key != HotKey.DefaultMenu)
                    AppLog.Info($"Оверлей игры (PID {pid}) не принял клавиши меню {key}: {reply ?? "нет ответа"}.");
                return;
            }
            catch (UnauthorizedAccessException ex)
            {
                AppLog.Warn($"Оверлей игры (PID {pid}): отклонено подключение к чужому pipe.", ex);
                _active.TryRemove(pid, out _);
                return;
            }
            catch
            {
                Thread.Sleep(300);   // pipe ещё не создан или занят другим обменом
            }
        }
    }

    /// <summary>
    /// Шлёт SHOW в pipe оверлея. false — оверлей недоступен/не ответил,
    /// вызывающий код должен показать обычный Avalonia-тост.
    /// </summary>
    public static bool Show(int pid)
    {
        if (!OperatingSystem.IsWindows() || !_active.ContainsKey(pid)) return false;
        try
        {
            lock (PipeLock)
            {
                // InOut гарантирует FILE_READ_ATTRIBUTES для GetNamedPipeServerProcessId.
                using var pipe = new NamedPipeClientStream(
                    ".", $"NL.OVL.{pid}", PipeDirection.InOut,
                    PipeOptions.CurrentUserOnly, TokenImpersonationLevel.None);
                pipe.Connect(400);
                VerifyServerPid(pipe, pid);
                var data = "SHOW"u8.ToArray();
                pipe.Write(data, 0, data.Length);
                pipe.Flush();
                return true;
            }
        }
        catch
        {
            // Pipe мёртв (игра крашнулась, DLL выгрузилась) — не повторяем.
            _active.TryRemove(pid, out _);
            return false;
        }
    }

    /// <summary>
    /// AGENT: команда агенту nl_agent.py (info, line, choices, vars …) — её
    /// выполняет главный поток игры. Возвращает код ответа агента и текст
    /// (обычно JSON); код &lt; 0 — ошибка: PYRC_* из overlay.cpp (−4 — игра не на
    /// Ren'Py, −3 — ещё не готова, −5 — не ответила вовремя), −100 — нет связи
    /// с оверлеем. Вызывать не из UI-потока: ответ может идти несколько секунд.
    /// </summary>
    public static (int Code, string Text) Agent(int pid, string command)
    {
        if (!OperatingSystem.IsWindows() || !_active.ContainsKey(pid)) return (-100, string.Empty);
        string? reply;
        try
        {
            reply = Exchange(pid, "AGENT " + command, 1500, 7000, 20000);
        }
        catch
        {
            // Занятый или пропавший pipe — не повод хоронить оверлей: если игра
            // закрылась, сессия сама снимет его с учёта.
            return (-100, string.Empty);
        }
        if (reply is null) return (-100, string.Empty);
        if (reply.StartsWith("ERR:", StringComparison.Ordinal))
            return (int.TryParse(reply.AsSpan(4), out var err) ? err : -100, string.Empty);
        if (!reply.StartsWith("OK ", StringComparison.Ordinal)) return (-100, string.Empty);

        var rest = reply.AsSpan(3);
        var space = rest.IndexOf(' ');
        var codeText = space < 0 ? rest : rest[..space];
        if (!int.TryParse(codeText, out var code)) return (-100, string.Empty);
        return (code, space < 0 ? string.Empty : rest[(space + 1)..].ToString());
    }

    /// <summary>
    /// Один обмен с DLL: команда → ответ. Чтение с таймаутом: игра может быть
    /// приостановлена, и блокирующее чтение повисло бы вместе с ней.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? Exchange(int pid, string command, int connectMs, int replyMs, int replyCap)
    {
        lock (PipeLock)
        {
            using var pipe = new NamedPipeClientStream(
                ".", $"NL.OVL.{pid}", PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                TokenImpersonationLevel.None);
            pipe.Connect(connectMs);
            VerifyServerPid(pipe, pid);
            var msg = System.Text.Encoding.UTF8.GetBytes(command);
            pipe.Write(msg, 0, msg.Length);
            pipe.Flush();
            pipe.ReadMode = PipeTransmissionMode.Message;

            var buf = new byte[replyCap];
            var total = 0;
            using var cts = new CancellationTokenSource(replyMs);
            do
            {
                var n = pipe.ReadAsync(buf.AsMemory(total, buf.Length - total), cts.Token)
                    .AsTask().GetAwaiter().GetResult();
                if (n <= 0) break;
                total += n;
            }
            while (!pipe.IsMessageComplete && total < buf.Length);
            return total > 0 ? System.Text.Encoding.UTF8.GetString(buf, 0, total) : null;
        }
    }

    /// <summary>
    /// SHOT: оверлей сохраняет backbuffer в момент Present/SwapBuffers —
    /// ровно тот кадр, что видит игрок (никаких «предыдущих кадров» и чёрных
    /// прямоугольников в эксклюзивном fullscreen). Ответ "OK"/"ERR"/null.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string? Shot(int pid, string pngPath)
    {
        if (!OperatingSystem.IsWindows() || !_active.ContainsKey(pid)) return null;
        try
        {
            return Exchange(pid, "SHOT " + pngPath, 500, 5000, 256);
        }
        catch
        {
            _active.TryRemove(pid, out _);
            return null;
        }
    }

    /// <summary>true — цель 32-битная (WOW64): нужен x86-инжектор и x86-DLL.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsWow64(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            IsWow64Process(p.Handle, out var wow);
            return wow;
        }
        catch { return false; }
    }

    /// <summary>Проверяет, что сервер pipe — именно ожидаемый процесс игры (защита от Pipe Squatting).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void VerifyServerPid(NamedPipeClientStream pipe, int expectedPid)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid)
            || serverPid != (uint)expectedPid)
        {
            throw new UnauthorizedAccessException(
                $"Pipe server PID mismatch: expected {expectedPid}, actual {serverPid}.");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr hProcess, out bool wow64Process);
}
