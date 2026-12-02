using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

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
/// Команды уходят по именованному pipe \\.\pipe\NL.OVL.&lt;pid&gt; ("SHOW").
/// Всё best-effort: любая ошибка = «оверлея нет», лаунчер и игра не
/// пострадают — используется Avalonia-тост ShotToastWindow как раньше.
/// </summary>
public static class OverlayService
{
    /// <summary>pid → оверлей заинжектен и pipe жив (предположительно).</summary>
    private static readonly ConcurrentDictionary<int, byte> _active = new();

    /// <summary>Папка с нативниками оверлея — overlay\ рядом с exe.</summary>
    private static string Dir => Path.Combine(PathHelper.BaseDirectory, "overlay");

    /// <summary>Активен ли оверлей в процессе (инъекция прошла успешно).</summary>
    public static bool IsActive(int pid) => _active.ContainsKey(pid);

    /// <summary>Инъекция в фоне — не блокирует старт игры, ошибки глушит.</summary>
    public static void InjectAsync(int pid)
    {
        _ = Task.Run(() =>
        {
            if (OperatingSystem.IsWindows())
                InjectInternal(pid);
        });
    }

    public static void Untrack(int pid) => _active.TryRemove(pid, out _);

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
        }
        catch { /* инъекция — best-effort */ }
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
            using var pipe = new NamedPipeClientStream(
                ".", $"NL.OVL.{pid}", PipeDirection.Out);
            pipe.Connect(400);
            var data = "SHOW"u8.ToArray();
            pipe.Write(data, 0, data.Length);
            pipe.Flush();
            return true;
        }
        catch
        {
            // Pipe мёртв (игра крашнулась, DLL выгрузилась) — не повторяем.
            _active.TryRemove(pid, out _);
            return false;
        }
    }

    /// <summary>
    /// CHEAT: выполняет Python-код в главном потоке Ren'Py (DLL ставит код
    /// в очередь, его забирает насос в config.periodic_callbacks; ждёт до 3 с).
    /// Ответ "OK" / "ERR:n" (n — PYRC_* из overlay.cpp) / null (нет оверлея
    /// либо pipe мёртв).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string? Cheat(int pid, string pythonCode)
    {
        if (!OperatingSystem.IsWindows() || !_active.ContainsKey(pid)) return null;
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", $"NL.OVL.{pid}", PipeDirection.InOut);
            pipe.Connect(500);
            var msg = System.Text.Encoding.UTF8.GetBytes("CHEAT " + pythonCode);
            pipe.Write(msg, 0, msg.Length);
            pipe.Flush();
            pipe.ReadMode = PipeTransmissionMode.Message;
            var buf = new byte[256];
            var n = pipe.Read(buf, 0, buf.Length);
            return n > 0 ? System.Text.Encoding.UTF8.GetString(buf, 0, n) : null;
        }
        catch
        {
            _active.TryRemove(pid, out _);
            return null;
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
            using var pipe = new NamedPipeClientStream(
                ".", $"NL.OVL.{pid}", PipeDirection.InOut);
            pipe.Connect(500);
            var msg = System.Text.Encoding.UTF8.GetBytes("SHOT " + pngPath);
            pipe.Write(msg, 0, msg.Length);
            pipe.Flush();
            pipe.ReadMode = PipeTransmissionMode.Message;
            var buf = new byte[64];
            var n = pipe.Read(buf, 0, buf.Length);
            return n > 0 ? System.Text.Encoding.UTF8.GetString(buf, 0, n) : null;
        }
        catch
        {
            _active.TryRemove(pid, out _);
            return null;
        }
    }

    /// <summary>
    /// Разблокировка галерей Ren'Py — шлёт unlock_gallery.py из overlay\.
    /// Возвращает текст результата для показа пользователю (или ошибку).
    /// </summary>
    public static string UnlockGallery(int pid)
    {
        if (!OperatingSystem.IsWindows()) return "Оверлей недоступен.";
        if (!_active.ContainsKey(pid))
            return "Оверлей не заинжектен в эту игру.";
        var file = Path.Combine(Dir, "unlock_gallery.py");
        if (!File.Exists(file))
            return "Не найден overlay\\unlock_gallery.py";
        var reply = Cheat(pid, File.ReadAllText(file));
        return reply switch
        {
            "OK" => "Галерея разблокирована",
            null => "Оверлей не ответил",
            { } r when r.StartsWith("ERR:") => $"Код ошибки: {r}",
            { } r => r,
        };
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr hProcess, out bool wow64Process);
}
