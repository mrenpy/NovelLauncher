using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace NovelLauncher.Helpers;

/// <summary>
/// Идущие игровые сессии — для сторожа зависаний (HangWatchdog), которому нельзя
/// трогать UI-поток и ViewModel. ViewModel сообщает о старте, ежеминутных
/// чекпоинтах и завершении; время между чекпоинтами считается по «бодрствующим»
/// часам сторожа (без сна). Так зависший интерфейс не мешает записать время игр
/// и передать их новому экземпляру. Потокобезопасен.
/// </summary>
public static class SessionRegistry
{
    private sealed class Entry
    {
        public required int GameId;
        public required string Title;
        public required Process Process;
        public int BaseSeconds;          // время в БД на момент последнего чекпоинта
        public long BaseAwakeMs;         // HangWatchdog.AwakeMs на момент чекпоинта
        public long? ExitAwakeMs;        // игра закрылась (замечено сторожем)
        public DateTime? ExitLocal;
    }

    /// <summary>
    /// Снимок сессии: что записать в БД и кого передать новому экземпляру.
    /// SavedSeconds — сколько уже лежит в БД (последний чекпоинт ViewModel).
    /// </summary>
    public readonly record struct Session(int GameId, int ProcessId, string Title, int Seconds,
        int SavedSeconds, bool Exited, DateTime? ExitedAt)
    {
        /// <summary>
        /// Для --attach: с какого момента новый экземпляр досчитывает время к значению из БД.
        /// Записали в БД — с «сейчас»; иначе — с «сейчас» минус незаписанное
        /// (по «бодрствующим» часам, то есть без сна).
        /// </summary>
        public AttachedGame ToAttached(bool persisted) => new(ProcessId, GameId,
            persisted ? DateTime.UtcNow : DateTime.UtcNow.AddSeconds(-Math.Max(0, Seconds - SavedSeconds)));
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<int, Entry> Entries = new();
    private static int _version;

    /// <summary>Растёт при каждом изменении (старт, чекпоинт, конец, выход игры) — сторож переписывает sessions.txt.</summary>
    public static int Version => Volatile.Read(ref _version);

    /// <summary>Сессия началась (или подхвачена после перезапуска). seconds — текущее время игры.</summary>
    public static void Begin(int gameId, string title, Process process, int seconds)
    {
        lock (Lock)
        {
            Entries[gameId] = new Entry
            {
                GameId = gameId, Title = title, Process = process,
                BaseSeconds = seconds, BaseAwakeMs = HangWatchdog.AwakeMs,
            };
            _version++;
        }
    }

    /// <summary>ViewModel записал время игры в БД — новая точка отсчёта.</summary>
    public static void Checkpoint(int gameId, int seconds)
    {
        lock (Lock)
            if (Entries.TryGetValue(gameId, out var e) && e.ExitAwakeMs is null)
            {
                e.BaseSeconds = seconds;
                e.BaseAwakeMs = HangWatchdog.AwakeMs;
                _version++;
            }
    }

    public static void End(int gameId)
    {
        lock (Lock)
            if (Entries.Remove(gameId)) _version++;
    }

    /// <summary>
    /// Отмечает игры, которые закрылись, пока ViewModel этого не видит (завис UI):
    /// их время дальше не растёт. Вызывается сторожем раз в секунду.
    /// </summary>
    public static void PollExits()
    {
        lock (Lock)
            foreach (var e in Entries.Values)
            {
                if (e.ExitAwakeMs is not null) continue;
                bool exited;
                try { exited = e.Process.HasExited; }
                catch { exited = true; }
                if (!exited) continue;
                e.ExitAwakeMs = HangWatchdog.AwakeMs;
                e.ExitLocal = DateTime.Now;
                _version++;
            }
    }

    public static List<Session> Snapshot()
    {
        var now = HangWatchdog.AwakeMs;
        lock (Lock)
            return Entries.Values.Select(e =>
            {
                var until = e.ExitAwakeMs ?? now;
                var seconds = e.BaseSeconds + (int)Math.Max(0, (until - e.BaseAwakeMs) / 1000);
                int pid;
                try { pid = e.Process.Id; } catch { pid = 0; }
                return new Session(e.GameId, pid, e.Title, seconds, e.BaseSeconds,
                    e.ExitAwakeMs is not null, e.ExitLocal);
            }).ToList();
    }

    // ---- Запись в БД: отдельный поток, созданный заранее (в аварии новые потоки
    //      не создаём — их старт может упереться в блокировку загрузчика). ----

    private sealed class PersistWork(IReadOnlyCollection<Session> sessions, int timeoutSec)
    {
        public IReadOnlyCollection<Session> Sessions { get; } = sessions;
        public int TimeoutSec { get; } = timeoutSec;
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Thread? _worker;
    private static readonly object WorkLock = new();
    private static readonly AutoResetEvent WorkReady = new(false);
    private static PersistWork? _activeWork;

    /// <summary>Создать поток записи — из HangWatchdog.Start.</summary>
    public static void StartWorker()
    {
        lock (WorkLock)
        {
            if (_worker is not null) return;
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "NL.PersistPlaytime" };
            _worker.Start();
        }
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            WorkReady.WaitOne();
            PersistWork? work;
            lock (WorkLock) work = _activeWork;
            if (work is null) continue;

            var ok = false;
            try
            {
                ok = PersistNow(work.Sessions, work.TimeoutSec);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Сторож: не удалось записать время игр в базу", ex);
            }
            finally
            {
                lock (WorkLock) _activeWork = null;
                work.Done.TrySetResult(ok);
            }
        }
    }

    /// <summary>
    /// Записывает время игр в БД напрямую через SQLite (без EF и без UI-потока),
    /// только в большую сторону; закрывшимся играм — и время последнего запуска.
    /// Ждёт не дольше timeoutMs. true — записано.
    /// </summary>
    public static bool Persist(IReadOnlyCollection<Session> sessions, int timeoutMs = 4000)
    {
        if (sessions.Count == 0) return true;
        PersistWork work;
        lock (WorkLock)
        {
            if (_worker is null || _activeWork is not null) return false; // прошлая запись ещё висит — не копим
            work = new PersistWork(sessions, Math.Max(1, timeoutMs / 1000 - 1));
            _activeWork = work;
            WorkReady.Set();
        }
        return work.Done.Task.Wait(timeoutMs) && work.Done.Task.Result;
    }

    private static bool PersistNow(IReadOnlyCollection<Session> sessions, int busyTimeoutSec)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = PathHelper.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = busyTimeoutSec,
        }.ToString());
        connection.Open();
        using var tx = connection.BeginTransaction(deferred: false);
        foreach (var s in sessions)
        {
            using (var command = connection.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText =
                    "UPDATE Games SET PlayTimeSeconds = $s WHERE Id = $id AND PlayTimeSeconds < $s";
                command.Parameters.AddWithValue("$s", s.Seconds);
                command.Parameters.AddWithValue("$id", s.GameId);
                command.ExecuteNonQuery();
            }
            if (s.ExitedAt is { } exitedAt)
            {
                // Тот же текстовый формат даты, что пишет EF Core (yyyy-MM-dd HH:mm:ss.FFFFFFF).
                using var command = connection.CreateCommand();
                command.Transaction = tx;
                command.CommandText = "UPDATE Games SET LastPlayed = $t WHERE Id = $id";
                command.Parameters.AddWithValue("$t", exitedAt);
                command.Parameters.AddWithValue("$id", s.GameId);
                command.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return true;
    }

    // ---- logs\sessions.txt: идущие игры для следующего экземпляра, если этот
    //      умрёт без штатного перезапуска (его закрыли из «Не отвечает», убили,
    //      второй запуск закрыл зависший). Пишет только поток сторожа. ----

    private static string SessionsFile => Path.Combine(PathHelper.BaseDirectory, "logs", "sessions.txt");

    /// <summary>Пишет logs\sessions.txt (PID лаунчера, затем PID:GAMEID:TICKS); пустой список — удаляет файл.</summary>
    public static void WriteSessionsFile(IEnumerable<AttachedGame> games)
    {
        try
        {
            var list = games.ToList();
            if (list.Count == 0)
            {
                DeleteSessionsFile();
                return;
            }
            var sb = new StringBuilder()
                .Append(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var g in list)
                sb.Append(FormattableString.Invariant(
                    $"{g.ProcessId}:{g.GameId}:{(g.CheckpointUtc ?? DateTime.UtcNow).Ticks}\n"));
            Directory.CreateDirectory(Path.GetDirectoryName(SessionsFile)!);
            var tmp = SessionsFile + ".tmp";
            File.WriteAllText(tmp, sb.ToString());
            File.Move(tmp, SessionsFile, overwrite: true);
        }
        catch
        {
            // Не критично: без файла следующий запуск просто не подхватит игры.
        }
    }

    /// <summary>Удаляет logs\sessions.txt, если его написал этот процесс (или он битый).</summary>
    public static void DeleteSessionsFile()
    {
        try
        {
            if (!File.Exists(SessionsFile)) return;
            var first = File.ReadLines(SessionsFile).FirstOrDefault();
            if (first is null
                || !int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                || pid == Environment.ProcessId)
                File.Delete(SessionsFile);
        }
        catch
        {
            // Не критично.
        }
    }

    /// <summary>
    /// Игры из logs\sessions.txt, написанного процессом launcherPid не раньше maxAge назад.
    /// Отбрасывает игры, чей процесс уже не тот: закрылся или PID занял процесс,
    /// запущенный позже отметки времени.
    /// </summary>
    public static List<AttachedGame> ReadSessionsFile(int launcherPid, TimeSpan maxAge)
    {
        var (writer, games) = ReadSessionsFileAny(maxAge);
        return writer == launcherPid ? games : new List<AttachedGame>();
    }

    /// <summary>
    /// Обычный запуск: остался свежий logs\sessions.txt от другого процесса — тот
    /// умер нештатно. Забираем его игры (живые) и удаляем файл. null — подбирать нечего.
    /// </summary>
    public static (int Pid, List<AttachedGame> Games)? TakeOrphaned(TimeSpan maxAge)
    {
        var (writer, games) = ReadSessionsFileAny(maxAge);
        if (writer == 0 || writer == Environment.ProcessId) return null;
        try { File.Delete(SessionsFile); } catch { /* не критично */ }
        return games.Count > 0 ? (writer, games) : null;
    }

    private static (int Writer, List<AttachedGame> Games) ReadSessionsFileAny(TimeSpan maxAge)
    {
        var result = new List<AttachedGame>();
        try
        {
            var file = new FileInfo(SessionsFile);
            if (!file.Exists || DateTime.UtcNow - file.LastWriteTimeUtc > maxAge) return (0, result);
            var lines = File.ReadAllLines(file.FullName);
            if (lines.Length == 0
                || !int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var writer))
                return (0, result);
            foreach (var line in lines.Skip(1))
            {
                var p = line.Split(':');
                if (p.Length == 3
                    && int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gamePid)
                    && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gameId)
                    && long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
                {
                    var checkpoint = new DateTime(ticks, DateTimeKind.Utc);
                    if (IsSameGameProcess(gamePid, checkpoint))
                        result.Add(new AttachedGame(gamePid, gameId, checkpoint));
                }
            }
            return (writer, result);
        }
        catch
        {
            return (0, result);
        }
    }

    /// <summary>Процесс жив и запущен не позже отметки (иначе PID достался другому процессу).</summary>
    private static bool IsSameGameProcess(int pid, DateTime checkpointUtc)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.StartTime.ToUniversalTime() <= checkpointUtc.AddSeconds(2);
        }
        catch
        {
            return false;
        }
    }
}
