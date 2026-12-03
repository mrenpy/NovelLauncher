using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;

namespace NovelLauncher.Helpers;

/// <summary>
/// Диагностика: раз в минуту смотрит, сколько CPU съел процесс. Если нагрузка
/// держится выше порога несколько минут подряд — пишет в лог, какие потоки
/// её дают (не чаще раза в 15 минут). Сам почти ничего не стоит: один замер
/// в минуту, без опроса стеков. Нужен, чтобы в следующий раз по логу было
/// видно, что грузит процессор на ноутбуке.
/// </summary>
public static class CpuMonitor
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMinutes(15);

    /// <summary>Порог: доля одного ядра (0.2 = 20%).</summary>
    private const double Threshold = 0.2;

    /// <summary>Сколько минут подряд выше порога, чтобы записать отчёт.</summary>
    private const int SustainedMinutes = 3;

    private static Timer? _timer;
    private static TimeSpan _lastProcessCpu;
    private static DateTime _lastSample;
    private static Dictionary<int, TimeSpan> _lastThreads = new();
    private static int _highMinutes;
    private static DateTime _lastReport = DateTime.MinValue;

    public static void Start()
    {
        if (_timer is not null) return;
        using (var p = Process.GetCurrentProcess())
        {
            _lastProcessCpu = p.TotalProcessorTime;
            _lastThreads = SnapshotThreads(p);
        }
        _lastSample = DateTime.UtcNow;
        _timer = new Timer(_ => Sample(), null, Interval, Interval);
    }

    private static void Sample()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            var now = DateTime.UtcNow;
            var cpu = p.TotalProcessorTime;
            var wall = (now - _lastSample).TotalSeconds;
            var threads = SnapshotThreads(p);
            if (wall > Interval.TotalSeconds * 2)
            {
                // Между замерами был сон: деление на «стену» со сном занизило бы
                // нагрузку и сбросило счётчик — начинаем отсчёт заново.
                _lastProcessCpu = cpu;
                _lastSample = now;
                _lastThreads = threads;
                return;
            }
            var load = wall > 0 ? (cpu - _lastProcessCpu).TotalSeconds / wall : 0; // в долях одного ядра

            _highMinutes = load >= Threshold ? _highMinutes + 1 : 0;
            if (_highMinutes >= SustainedMinutes && now - _lastReport >= ReportEvery)
            {
                _lastReport = now;
                AppLog.Write("WRN", "Cpu", BuildReport(load, wall, threads, p), null, key: "Cpu|report");
            }

            _lastProcessCpu = cpu;
            _lastSample = now;
            _lastThreads = threads;
        }
        catch
        {
            // Диагностика не должна мешать работе.
        }
    }

    private static string BuildReport(double load, double wall, Dictionary<int, TimeSpan> threads, Process p)
    {
        var top = threads
            .Select(t => (Id: t.Key, Delta: t.Value - (_lastThreads.TryGetValue(t.Key, out var prev) ? prev : TimeSpan.Zero)))
            .OrderByDescending(t => t.Delta)
            .Take(5);

        var sb = new StringBuilder()
            .Append($"Высокая нагрузка {_highMinutes} мин подряд: {load * 100:0}% одного ядра ")
            .Append($"({load * 100 / Environment.ProcessorCount:0}% всего CPU), ")
            .Append($"память {p.PrivateMemorySize64 / (1024 * 1024)} МБ, потоков {threads.Count}, ")
            .Append($"отрисовка: {(StartupOptions.Current.SoftwareRendering ? "процессор" : "видеокарта")}. ")
            .Append("Самые загруженные потоки за минуту:");
        foreach (var (id, delta) in top)
        {
            sb.Append($" #{id}");
            if (ThreadName(id) is { Length: > 0 } name)
                sb.Append($" «{name}»");
            sb.Append($"={delta.TotalSeconds * 100 / wall:0}%");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Имя потока из Windows (GetThreadDescription): .NET и Avalonia подписывают
    /// свои потоки — например, поток отрисовки называется «DwmRenderTimerLoop».
    /// По нему в отчёте сразу видно, кто грузит процессор.
    /// </summary>
    private static string? ThreadName(int threadId)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return null;
        var handle = OpenThread(ThreadQueryLimitedInformation, false, (uint)threadId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            if (GetThreadDescription(handle, out var text) < 0 || text == IntPtr.Zero) return null;
            try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(text); }
            finally { LocalFree(text); }
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint ThreadQueryLimitedInformation = 0x0800;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern int GetThreadDescription(IntPtr thread, out IntPtr description);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static Dictionary<int, TimeSpan> SnapshotThreads(Process p)
    {
        var result = new Dictionary<int, TimeSpan>();
        foreach (ProcessThread t in p.Threads)
        {
            try { result[t.Id] = t.TotalProcessorTime; }
            catch { /* поток успел завершиться */ }
            finally { t.Dispose(); }
        }
        return result;
    }
}
