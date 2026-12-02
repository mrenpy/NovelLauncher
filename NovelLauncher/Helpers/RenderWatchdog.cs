using System;
using System.Collections.Generic;
using System.Threading;

namespace NovelLauncher.Helpers;

/// <summary>
/// Сторож отрисовки.
///
/// В Avalonia 12.1.5 на Windows есть известная беда: если после сна ноутбука,
/// сбоя или обновления видеодрайвера видеоустройство не пересоздаётся, движок
/// не сдаётся и не делает пауз — на каждом кадре заново пытается создать
/// устройство (≈0.1 с CPU на попытку) и пишет «Exception in render loop».
/// Один поток уходит в 100%, на 4-поточном CPU это 25%, и так — до перезапуска.
///
/// Сторож считает эти ошибки. Разовая ошибка при пробуждении — норма, движок
/// справляется сам. Если же ошибки идут непрерывно дольше SustainedFor —
/// просим перезапуск (RecoveryRequested). Вызывается из потока отрисовки,
/// потокобезопасен.
/// </summary>
public static class RenderWatchdog
{
    /// <summary>Сколько секунд подряд должны идти ошибки, чтобы это считалось зависанием.</summary>
    private static readonly TimeSpan SustainedFor = TimeSpan.FromSeconds(20);

    /// <summary>Пауза без ошибок, после которой серия считается законченной.</summary>
    private static readonly TimeSpan QuietGap = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Минимум ошибок за SustainedFor. Обычно их десятки в секунду, но если DWM
    /// перестал подтверждать кадры, Avalonia тикает по своему таймеру примерно
    /// раз в 1.5–1.8 с — это ~11–13 ошибок за 20 с; порог взят с запасом.
    /// </summary>
    private const int MinErrors = 8;

    private static readonly object Lock = new();
    private static readonly Queue<long> Recent = new();
    private static long _burstStart;
    private static long _last = long.MinValue / 2;
    private static Exception? _lastError;
    private static int _triggered;

    /// <summary>Отрисовка зависла в цикле ошибок — нужен перезапуск. Вызывается не на UI-потоке.</summary>
    public static event Action? RecoveryRequested;

    public static void ReportRenderLoopException(Exception? error)
    {
        if (Volatile.Read(ref _triggered) != 0) return;

        // Монотонные часы: перевод системного времени не ломает подсчёт.
        var now = Environment.TickCount64;
        bool fire;
        int count;
        Exception? lastError;
        lock (Lock)
        {
            if (now - _last > (long)QuietGap.TotalMilliseconds)
            {
                _burstStart = now; // новая серия
                Recent.Clear();
            }
            _last = now;
            if (error is not null) _lastError = error;
            lastError = _lastError;

            Recent.Enqueue(now);
            while (Recent.Count > 0 && now - Recent.Peek() > (long)SustainedFor.TotalMilliseconds)
                Recent.Dequeue();
            count = Recent.Count;

            fire = now - _burstStart >= (long)SustainedFor.TotalMilliseconds && count >= MinErrors;
        }

        if (!fire || Interlocked.Exchange(ref _triggered, 1) != 0) return;

        // Последнее исключение — целиком: именно оно повторяется и грузит процессор.
        AppLog.Warn($"Отрисовка не восстанавливается: ошибки цикла отрисовки идут больше " +
                    $"{SustainedFor.TotalSeconds:0} с ({count} за последние {SustainedFor.TotalSeconds:0} с). " +
                    "Перезапуск. Последняя ошибка:", lastError);
        RecoveryRequested?.Invoke();
    }

    /// <summary>Перезапуск не удался — снова следить (сработает на следующей серии ошибок).</summary>
    public static void Rearm()
    {
        lock (Lock)
        {
            Recent.Clear();
            _last = long.MinValue / 2;
        }
        Volatile.Write(ref _triggered, 0);
    }
}
