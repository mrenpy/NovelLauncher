using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using NovelLauncher.Converters;
using NovelLauncher.Data;
using NovelLauncher.Helpers;
using NovelLauncher.Models;

namespace NovelLauncher.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly List<Game> _allGames = new();
    private readonly HashSet<int> _runningGameIds = new();

    /// <summary>Живые процессы игр по Id — нужны для принудительного завершения при закрытии.</summary>
    private readonly Dictionary<int, Process> _runningProcesses = new();

    /// <summary>Задачи игровых сессий — завершаются после записи времени в БД.</summary>
    private readonly Dictionary<int, Task> _runningSessions = new();

    [ObservableProperty]
    private ObservableCollection<Game> _games = new();

    [ObservableProperty]
    private Game? _selectedGame;

    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>true, пока процесс выбранной игры жив.</summary>
    [ObservableProperty]
    private bool _isSelectedGameRunning;

    /// <summary>Выбранные игры — привязано к ListBox.SelectedItems.</summary>
    public ObservableCollection<Game> SelectedGames { get; } = new();

    /// <summary>
    /// Теги выбранной игры как ObservableCollection — UI реагирует
    /// на изменения мгновенно (в отличие от Game.Tags — List).
    /// </summary>
    public ObservableCollection<Tag> SelectedGameTags { get; } = new();

    /// <summary>Жанры выбранной игры как чипы (Game.Genres — строка через запятую).</summary>
    public ObservableCollection<string> SelectedGameGenres { get; } = new();

    /// <summary>Плитки блока «Похожие игры» (максимум 6).</summary>
    public ObservableCollection<Game> SimilarGames { get; } = new();

    /// <summary>Варианты запуска выбранной игры для меню под «ИГРАТЬ» («Основной» + сезоны).</summary>
    public ObservableCollection<LaunchOption> LaunchOptions { get; } = new();

    /// <summary>Скриншоты выбранной игры — файлы из screenshots/&lt;название&gt;/ (новейшие первыми).</summary>
    public ObservableCollection<ScreenshotItem> Screenshots { get; } = new();

    /// <summary>Есть ли скриншоты у выбранной игры — видимость блока карусели.</summary>
    public bool HasScreenshots => Screenshots.Count > 0;

    /// <summary>Номер актуальной загрузки миниатюр — устаревшие циклы загрузки выходят.</summary>
    private int _shotsVersion;

    /// <summary>Номер последнего вызова SyncScreenshots — отменяет отложенную очистку ленты.</summary>
    private int _shotsSyncToken;

    /// <summary>Ограничитель параллельного декодирования миниатюр скриншотов.</summary>
    private readonly SemaphoreSlim _shotLoadGate = new(2, 2);

    /// <summary>Сколько первых миниатюр прогреть сразу (видимые + следующая страница).</summary>
    private const int InitialShotPreloadCount = 8;

    /// <summary>Рамка миниатюры скриншота в пикселях: плитка 206×116 DIP при текущем масштабе.</summary>
    private static (int Width, int Height) ShotThumbBox => ThumbnailCache.PixelBox(206, 116);

    // ---------- Фон главного окна ----------

    /// <summary>Фоновый арт выбранной игры, декодированный под размер экрана.</summary>
    [ObservableProperty]
    private Bitmap? _backgroundImage;

    /// <summary>Заранее размытая копия фона (вместо живого BlurEffect).</summary>
    [ObservableProperty]
    private Bitmap? _backgroundBlurImage;

    /// <summary>Размер области фона в DIP; пока окно его не сообщило — фон не грузим.</summary>
    private Size? _bgViewport;

    /// <summary>Рамка декодирования фона в пикселях (размер экрана).</summary>
    private PixelSize _bgDecodeBox = new(1920, 1080);

    /// <summary>
    /// Что показано сейчас и что запрошено последним (ключ: файл + рамка декодирования).
    /// Загрузка, закончившаяся под другой ключ, чем запрошенный, выбрасывается.
    /// </summary>
    private string? _bgShownKey;
    private string? _bgRequestedKey;

    /// <summary>Оценка выбранной игры — зеркалит SelectedGame.Rating для реактивных точек.</summary>
    [ObservableProperty]
    private UserRating _selectedRating;

    /// <summary>Открыто ли меню выбора варианта под кнопкой «ИГРАТЬ».</summary>
    [ObservableProperty]
    private bool _seasonMenuOpen;

    /// <summary>Опции выпадающего списка сортировки.</summary>
    public SortOption[] SortOptions { get; } =
    {
        new("По названию (А–Я)", "А–Я", SortMode.TitleAsc),
        new("По названию (Я–А)", "Я–А", SortMode.TitleDesc),
        new("По времени в игре", "Время", SortMode.PlayTimeDesc),
        new("Сначала новые", "Новые", SortMode.AddedDesc),
    };

    [ObservableProperty]
    private SortOption _selectedSort = null!;

    /// <summary>Фильтр по статусу: null = все игры.</summary>
    [ObservableProperty]
    private GameStatus? _statusFilter;

    /// <summary>Фильтр по тегу (клик по чипу в «Метках»): null = выключен.</summary>
    [ObservableProperty]
    private Tag? _tagFilter;

    /// <summary>Фильтр по разработчику (клик по значению в деталях): null = выключен.</summary>
    [ObservableProperty]
    private string? _authorFilter;

    /// <summary>Фильтр по движку: null = выключен.</summary>
    [ObservableProperty]
    private EngineType? _engineFilter;

    /// <summary>Фильтр по статусу разработки: null = выключен.</summary>
    [ObservableProperty]
    private DevStatus? _devStatusFilter;

    /// <summary>Фильтр по жанру (клик по чипу жанра в деталях): null = выключен.</summary>
    [ObservableProperty]
    private string? _genreFilter;

    /// <summary>Список пуст — по фильтру или вообще.</summary>
    public bool IsEmpty => Games.Count == 0;

    public string EmptyStateText => _allGames.Count == 0
        ? "Библиотека пуста"
        : "Ничего не найдено";

    /// <summary>Подсказка под заголовком пустого списка: что сделать дальше.</summary>
    public string EmptyStateHint => _allGames.Count == 0
        ? "Меню «Файл» → «Добавить игру»"
        : "Измените запрос или снимите фильтры";

    public bool IsSingleSelect => SelectedGames.Count == 1;

    /// <summary>Показывать ли блок «Похожие игры».</summary>
    public bool ShowSimilarGames => IsSingleSelect && SimilarGames.Count > 0;

    public string PlayButtonText => IsSelectedGameRunning ? "В ИГРЕ…" : "ИГРАТЬ";

    /// <summary>
    /// Почему «ИГРАТЬ» недоступна — подсказка на отключённой кнопке.
    /// null, когда игру можно запустить (подсказки нет).
    /// </summary>
    public string? PlayDisabledReason =>
        SelectedGame is not { } g ? null
        : _runningGameIds.Contains(g.Id) ? "Игра уже запущена"
        : _deletingGameIds.Contains(g.Id) ? "Файлы игры удаляются"
        : !g.IsInstalled ? "Файлы игры не найдены — укажите путь в редакторе (⚙)"
        : null;

    /// <summary>Фабрика диалога добавления/редактирования (ставится из MainWindow).</summary>
    public Func<AddEditGameViewModel, Task<AddEditGameViewModel?>>? ShowGameEditorAsync { get; set; }

    /// <summary>Показ окна настроек. Выставляется из MainWindow.</summary>
    public Func<SettingsViewModel, Task>? ShowSettingsAsync { get; set; }

    /// <summary>Показ окна статистики. Выставляется из MainWindow.</summary>
    public Func<StatisticsViewModel, Task>? ShowStatisticsAsync { get; set; }

    /// <summary>Показ окна подтверждения. Выставляется из MainWindow.</summary>
    public Func<ConfirmDialogViewModel, Task<bool>>? ShowConfirmAsync { get; set; }

    /// <summary>Показ сообщения об ошибке. Выставляется из MainWindow.</summary>
    public Action<string>? ShowError { get; set; }

    /// <summary>Немодальное информационное уведомление (скриншот сохранён и т.п.).</summary>
    public Action<string>? ShowInfo { get; set; }

    /// <summary>Оверлей-тост поверх игры (путь файла, прямоугольник окна игры).</summary>
    public Action<string, System.Drawing.Rectangle>? ShowScreenshotToast { get; set; }

    /// <summary>Показ окна-компаньона (заметки, прохождение, подсказки) для игры.</summary>
    public Action<Game>? ShowCompanion { get; set; }

    /// <summary>Закрыть окно-компаньон, если оно открыто для этой игры (Id).</summary>
    public Action<int>? CloseCompanion { get; set; }

    /// <summary>Системный дескриптор главного окна — владелец окон Windows (вопрос о корзине).</summary>
    public Func<IntPtr>? WindowHandle { get; set; }

    public MainViewModel()
    {
        SelectedGames.CollectionChanged += (_, _) => OnSelectionChanged();

        // Хук клавиатуры ставится только пока запущена игра (ScreenshotService.Track).
        ScreenshotService.ShotSaved += OnShotSaved;

        // В игре выбрали «Заметки и подсказки» в меню оверлея.
        OverlayService.CompanionRequested += OnCompanionRequested;

        // Клавиши меню оверлея и скриншота из настроек; подпись на уведомлении
        // о скриншоте в игре рисуется под клавишу — в фоне, запуск не ждёт.
        HotKeys.Load();
        HotKeys.Changed += () => Task.Run(OverlayToast.Sync);
        Task.Run(OverlayToast.Sync);

        LoadData();
        SelectedSort = SortOptions[0];
        ApplyFilter(); // внутри выберет первую игру, если выбор пуст
    }

    partial void OnSearchTextChanged(string value)
    {
        // Очистка поиска (крестик, переход из статистики) — сразу; набор текста — с паузой.
        if (string.IsNullOrEmpty(value)) ApplyFilter();
        else ScheduleSearch();
    }

    partial void OnSelectedSortChanged(SortOption value) => ApplyFilter();

    partial void OnStatusFilterChanged(GameStatus? value) => ApplyFilter();

    partial void OnTagFilterChanged(Tag? value) => ApplyFilter();

    partial void OnAuthorFilterChanged(string? value) => ApplyFilter();

    partial void OnEngineFilterChanged(EngineType? value) => ApplyFilter();

    partial void OnDevStatusFilterChanged(DevStatus? value) => ApplyFilter();

    partial void OnGenreFilterChanged(string? value) => ApplyFilter();

    /// <summary>Версия выбранной игры для панели деталей (прочерк, если пусто).</summary>
    public string SelectedGameVersion =>
        string.IsNullOrWhiteSpace(SelectedGame?.Version) ? "—" : SelectedGame!.Version;

    /// <summary>Разработчик выбранной игры для панели деталей (прочерк, если пусто).</summary>
    public string SelectedGameAuthorText =>
        string.IsNullOrWhiteSpace(SelectedGame?.Author) ? "—" : SelectedGame!.Author;

    /// <summary>Размер файлов выбранной игры (прочерк, если не вычислялся).</summary>
    public string SelectedGameSize =>
        SelectedGame is { SizeBytes: > 0 } g ? PathHelper.FormatSize(g.SizeBytes) : "—";

    /// <summary>«Да/Нет» — есть ли файлы выбранной игры на диске.</summary>
    public string SelectedGameInstalledText =>
        SelectedGame?.IsInstalled == true ? "Да" : "Нет";

    // Прокси статистики: Game — POCO без INPC, поэтому статус/время/дата
    // биндятся на VM-свойства и обновляются NotifySelectedStats().
    public GameStatus? SelectedGameStatus => SelectedGame?.Status;
    public int SelectedGamePlayTimeSeconds => SelectedGame?.PlayTimeSeconds ?? 0;
    public DateTime? SelectedGameLastPlayed => SelectedGame?.LastPlayed;

    /// <summary>Перечитать прокси статистики выбранной игры в UI.</summary>
    private void NotifySelectedStats()
    {
        OnPropertyChanged(nameof(SelectedGameStatus));
        OnPropertyChanged(nameof(SelectedGamePlayTimeSeconds));
        OnPropertyChanged(nameof(SelectedGameLastPlayed));
    }

    partial void OnSelectedGameChanged(Game? value)
    {
        UpdateRunningState();
        SyncSelectedGameTags();
        SyncSelectedGameGenres();
        SyncSimilarGames();
        SyncLaunchOptions();
        SelectedRating = value?.Rating ?? UserRating.None;
        OnPropertyChanged(nameof(SelectedGameVersion));
        OnPropertyChanged(nameof(SelectedGameAuthorText));
        OnPropertyChanged(nameof(SelectedGameSize));
        OnPropertyChanged(nameof(SelectedGameInstalledText));
        NotifySelectedStats();
        RequestBackground();
    }

    private void OnSelectionChanged()
    {
        SelectedGame = SelectedGames.FirstOrDefault();
        OnPropertyChanged(nameof(IsSingleSelect));
        OnPropertyChanged(nameof(ShowSimilarGames));
        SyncScreenshots();
    }

    /// <summary>
    /// Скриншоты — живой рескан папки игры (никаких записей в БД):
    /// подхватывает и удалённые, и добавленные извне файлы.
    /// </summary>
    public void SyncScreenshots()
    {
        var token = ++_shotsSyncToken;
        var game = SelectedGame;
        if (game is null)
        {
            // Выбор при поиске/фильтрации «моргает»: null и сразу та же игра.
            // Ленту очищаем не сразу, а только если выбор так и остался пустым —
            // иначе каждое нажатие клавиши в поиске пересобирало бы её с нуля.
            if (Screenshots.Count > 0)
                Dispatcher.UIThread.Post(() =>
                {
                    if (token == _shotsSyncToken) ApplyScreenshotFiles(new List<string>());
                }, DispatcherPriority.Background);
            return;
        }

        ApplyScreenshotFiles(ListScreenshotFiles(game.Title));
    }

    private void ApplyScreenshotFiles(List<string> files)
    {
        // Ничего не поменялось (частый случай: окно просто снова получило фокус).
        if (files.Count == Screenshots.Count
            && files.SequenceEqual(Screenshots.Select(s => s.Path), StringComparer.OrdinalIgnoreCase))
            return;

        // Уже загруженные миниатюры переиспользуем, ушедшие — освобождаем.
        var existing = new Dictionary<string, ScreenshotItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Screenshots)
            existing[item.Path] = item;

        var next = new List<ScreenshotItem>(files.Count);
        foreach (var f in files)
            next.Add(existing.Remove(f, out var item)
                ? item
                : new ScreenshotItem(f));

        Screenshots.Clear();
        foreach (var item in next)
            Screenshots.Add(item);
        foreach (var removed in existing.Values)
            removed.Dispose();

        OnPropertyChanged(nameof(HasScreenshots));
        _ = LoadScreenshotThumbnailsAsync(++_shotsVersion);
    }

    private static List<string> ListScreenshotFiles(string gameTitle)
    {
        var dir = ScreenshotService.DirFor(gameTitle);
        if (!Directory.Exists(dir)) return new List<string>();

        return Directory
            .EnumerateFiles(dir)
            .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
    }

    /// <summary>
    /// Загружает миниатюру для материализованного в VirtualizingStackPanel элемента:
    /// мгновенно из LRU-кэша либо асинхронно через ограниченный пул _shotLoadGate.
    /// </summary>
    public void EnsureScreenshotThumbnail(ScreenshotItem item)
    {
        if (item.IsDisposed || item.Thumbnail is not null) return;
        var box = ShotThumbBox;
        if (ThumbnailCache.Screenshots.TryGet(item.Path, box.Width, box.Height) is { } cached)
        {
            item.SetThumbnail(cached);
            return;
        }
        if (item.IsLoading) return;
        _ = LoadSingleScreenshotThumbnailAsync(item, _shotsVersion, warmCacheOnly: false);
    }

    private async Task LoadSingleScreenshotThumbnailAsync(ScreenshotItem item, int version, bool warmCacheOnly)
    {
        if (item.IsDisposed || item.IsLoading || item.Thumbnail is not null) return;
        item.IsLoading = true;
        try
        {
            await _shotLoadGate.WaitAsync();
            Bitmap? bitmap = null;
            try
            {
                if (version != _shotsVersion || item.IsDisposed || item.Thumbnail is not null) return;
                if (!warmCacheOnly && !item.IsRealized) return;

                var path = item.Path;
                var box = ShotThumbBox;
                bitmap = await Task.Run(() => ThumbnailCache.Screenshots.GetOrLoad(path, box.Width, box.Height));
            }
            catch
            {
                // Битый/занятый файл — остаётся пустая плитка.
            }
            finally
            {
                _shotLoadGate.Release();
            }

            if (version == _shotsVersion)
                item.SetThumbnail(bitmap, requireRealized: true);
        }
        finally
        {
            item.IsLoading = false;
        }
    }

    /// <summary>
    /// Прогревает только первые несколько миниатюр в кэш (видимые + следующая страница),
    /// не декодируя жадно всю галерею из сотен скриншотов — остальное догружает
    /// виртуализация через EnsureScreenshotThumbnail.
    /// </summary>
    private async Task LoadScreenshotThumbnailsAsync(int version)
    {
        var preload = Screenshots.Take(InitialShotPreloadCount).ToList();
        foreach (var item in preload)
        {
            if (version != _shotsVersion) return; // ленту пересобрали — продолжит новый цикл
            if (item.IsDisposed || item.IsLoading || item.Thumbnail is not null) continue;
            await LoadSingleScreenshotThumbnailAsync(item, version, warmCacheOnly: true);
        }
    }

    // ---------- Фон ----------

    /// <summary>
    /// Окно сообщает размер области фона (DIP) и размер экрана (пиксели).
    /// Первый вызов запускает загрузку фона. Если поменялся только размер окна —
    /// файл не перечитывается: пересчитывается лишь размытая копия (миллисекунды).
    /// </summary>
    public void SetBackgroundViewport(Size viewportDip, PixelSize decodeBox)
    {
        if (viewportDip.Width < 1 || viewportDip.Height < 1) return;
        _bgViewport = viewportDip;
        _bgDecodeBox = decodeBox;
        if (_bgShown is { } shown) EnsureBlur(shown);
        RequestBackground();
    }

    /// <summary>
    /// Запросить фон выбранной игры. Декодирование и размытие — в фоне,
    /// старая картинка остаётся на экране, пока не готова новая.
    /// </summary>
    private void RequestBackground()
    {
        if (_bgViewport is not { } viewport) return;

        // Ключ — файл и рамка декодирования (экран). Размер окна в ключ не входит:
        // от него зависит только размытая копия, её пересчитывает EnsureBlur.
        var path = ResolveImageFile(SelectedGame?.BackgroundPath);
        var key = path is null
            ? null
            : FormattableString.Invariant(
                $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}|{_bgDecodeBox.Width}x{_bgDecodeBox.Height}");

        if (key == _bgRequestedKey) return; // уже запрошено
        _bgRequestedKey = key;              // всё, что грузится под другой ключ, — больше не нужно

        if (key == _bgShownKey) return;     // вернулись к тому, что на экране

        if (path is null)
        {
            // Выбор при фильтрации «моргает»: null и сразу та же игра.
            // Гасим фон не сразу, а если выбор так и остался пустым.
            Dispatcher.UIThread.Post(() =>
            {
                if (_bgRequestedKey is null) ShowBackground(null, null);
            }, DispatcherPriority.Background);
            return;
        }

        // Недавно показанный фон — сразу из кэша, без декодирования.
        if (FindCachedBackground(key!) is { } cached)
        {
            ShowBackground(cached, key);
            return;
        }

        StartBackgroundLoad(path, key!, viewport);
    }

    /// <summary>Ключи фонов, которые сейчас декодируются: один файл не грузим дважды.</summary>
    private readonly HashSet<string> _bgLoading = new();

    private void StartBackgroundLoad(string path, string key, Size viewport)
    {
        // Тот же файл уже в работе (например, выбор «моргнул» на той же игре) —
        // дожидаемся его, а не начинаем заново.
        if (!_bgLoading.Add(key)) return;
        _ = LoadBackgroundAsync(path, key, _bgDecodeBox, viewport);
    }

    private async Task LoadBackgroundAsync(string path, string key, PixelSize box, Size viewport)
    {
        BackgroundEntry? entry = null;
        var skipped = false;
        try
        {
            (entry, skipped) = await Task.Run(() =>
            {
                // Пока ждали очереди, выбрали другую игру — не тратим CPU.
                if (Volatile.Read(ref _bgRequestedKey) != key)
                    return ((BackgroundEntry?)null, true);

                using var decoded = ImageDecoder.DecodeToFill(path, box.Width, box.Height);
                if (decoded is null) return (null, false);

                var blurSource = ImageDecoder.MakeBlurSource(decoded);
                return (new BackgroundEntry(key, ImageDecoder.ToAvalonia(decoded), blurSource)
                {
                    Blur = ImageDecoder.MakeBlurredBackground(blurSource, viewport.Width, viewport.Height),
                    BlurViewport = viewport,
                }, false);
            });
        }
        catch
        {
            // Битый файл — фон просто пустой, как раньше.
        }
        finally
        {
            _bgLoading.Remove(key); // продолжение — на UI-потоке, как и все обращения к _bgLoading
        }

        if (key != _bgRequestedKey)
        {
            entry?.Release(); // пока грузили, выбрали другую игру
            return;
        }

        if (skipped)
        {
            // Загрузку пропустили, а этот фон снова нужен (вернулись к игре) — грузим.
            if (_bgViewport is { } vp) StartBackgroundLoad(path, key, vp);
            return;
        }

        if (entry is null)
        {
            ShowBackground(null, key); // не загрузился — пусто, повторно не пытаемся
            return;
        }

        _bgCache.AddFirst(entry);
        ShowBackground(entry, key);
    }

    // Последние показанные фоны: возврат к недавней игре — мгновенный.
    // Держим немного — каждый фон занимает ~8 МБ (и столько же на видеокарте).
    private const int BackgroundCacheSize = 3;
    private readonly LinkedList<BackgroundEntry> _bgCache = new();
    private BackgroundEntry? _bgShown;

    /// <summary>
    /// Фон в кэше: резкая картинка под экран, уменьшенная копия для размытия
    /// и сама размытая копия под текущий размер окна. После загрузки все поля
    /// трогаются только на UI-потоке.
    /// </summary>
    private sealed class BackgroundEntry(string key, Bitmap sharp, SkiaSharp.SKBitmap blurSource)
    {
        public string Key { get; } = key;
        public Bitmap Sharp { get; } = sharp;
        public SkiaSharp.SKBitmap BlurSource { get; } = blurSource;
        public Bitmap? Blur { get; set; }
        public Size BlurViewport { get; set; }

        /// <summary>Освободить всё. Вызывать, только когда Image на эти картинки уже не смотрит.</summary>
        public void Release()
        {
            ImageDecoder.DisposeLater(Sharp);
            ImageDecoder.DisposeLater(Blur);
            BlurSource.Dispose(); // наша, рендер её не видит
        }
    }

    private BackgroundEntry? FindCachedBackground(string key)
    {
        for (var node = _bgCache.First; node is not null; node = node.Next)
            if (node.Value.Key == key)
                return node.Value;
        return null;
    }

    /// <summary>
    /// Размытая копия должна соответствовать текущему размеру окна (её кадр —
    /// та же часть картинки, что видна в окне). Если окно поменяло размер —
    /// пересчитываем из уменьшенной копии прямо здесь: это пара миллисекунд.
    /// </summary>
    private void EnsureBlur(BackgroundEntry entry)
    {
        if (_bgViewport is not { } viewport || entry.BlurViewport == viewport) return;

        Bitmap? blur = null;
        try
        {
            blur = ImageDecoder.MakeBlurredBackground(entry.BlurSource, viewport.Width, viewport.Height);
        }
        catch
        {
            // Без размытого слоя фон просто резкий до низа.
        }

        var old = entry.Blur;
        entry.Blur = blur;
        entry.BlurViewport = viewport;
        if (ReferenceEquals(entry, _bgShown))
            BackgroundBlurImage = blur;
        ImageDecoder.DisposeLater(old); // Image уже смотрит на новую копию
    }

    private void ShowBackground(BackgroundEntry? entry, string? key)
    {
        if (entry is not null) EnsureBlur(entry);

        BackgroundImage = entry?.Sharp;
        BackgroundBlurImage = entry?.Blur;
        _bgShown = entry;
        _bgShownKey = key;

        if (entry is null) return;

        // Показанный — самый свежий; лишние старые освобождаем.
        // Показанный фон не вытесняется никогда: Image смотрит на него.
        _bgCache.Remove(entry);
        _bgCache.AddFirst(entry);
        while (_bgCache.Count > BackgroundCacheSize)
        {
            var victim = _bgCache.Last!.Value;
            if (ReferenceEquals(victim, _bgShown)) break;
            _bgCache.RemoveLast();
            victim.Release();
        }
    }

    /// <summary>Имя файла из БД (или абсолютный путь) -> существующий файл или null.</summary>
    private static string? ResolveImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var full = Path.IsPathFullyQualified(path) ? path : Path.Combine(PathHelper.ImagesDirectory, path);
        return File.Exists(full) ? full : null;
    }

    /// <summary>
    /// Скриншот записан — обновляем ленту и показываем подтверждение.
    /// Сначала пробуем инъекционный оверлей (рисует внутри кадра игры,
    /// виден и в эксклюзивном fullscreen); если его нет — обычный
    /// topmost-тост Avalonia как раньше.
    /// </summary>
    private void OnShotSaved(int processId, int gameId, string filePath, System.Drawing.Rectangle gameRect)
    {
        var overlayShown = OverlayService.Show(processId);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (SelectedGame?.Id == gameId)
                SyncScreenshots();
            if (!overlayShown)
                ShowScreenshotToast?.Invoke(filePath, gameRect);
        });
    }

    /// <summary>Открыть скриншот в просмотрщике ОС. Если ассоциации нет —
    /// вместо краша открываем проводник с выделенным файлом.</summary>
    [RelayCommand]
    private void OpenScreenshot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            try { OpenInExplorer(path, selectFile: true); } catch { }
        }
    }

    /// <summary>Удалить скриншот — файл уходит в корзину, без записей в БД.</summary>
    [RelayCommand]
    private void DeleteScreenshot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var screenshotsRoot = Path.Combine(PathHelper.BaseDirectory, "screenshots");
        if (!PathHelper.IsPathInsideDirectory(path, screenshotsRoot))
        {
            AppLog.Warn($"Отклонён небезопасный путь удаления скриншота: {path}");
            return;
        }
        var fullPath = Path.GetFullPath(path);
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(fullPath,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch
        {
            try { if (File.Exists(fullPath)) File.Delete(fullPath); } catch { }
        }
        SyncScreenshots();
    }

    /// <summary>Пересобирает видимый список тегов выбранной игры.</summary>
    private void SyncSelectedGameTags()
    {
        SelectedGameTags.Clear();
        if (SelectedGame is null) return;

        foreach (var tag in SelectedGame.Tags.OrderBy(t => t.Name))
            SelectedGameTags.Add(tag);
    }

    /// <summary>Пересобирает видимые чипы жанров выбранной игры.</summary>
    private void SyncSelectedGameGenres()
    {
        SelectedGameGenres.Clear();
        if (SelectedGame is null) return;

        foreach (var genre in SelectedGame.Genres.Split(',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            SelectedGameGenres.Add(genre);
        }
    }

    /// <summary>
    /// Подбор похожих: общие теги ×2 + общие жанры ×1, топ-5 по убыванию оценки.
    /// Игры без общих тегов и жанров не попадают в список.
    /// </summary>
    private void SyncSimilarGames()
    {
        SimilarGames.Clear();
        var game = SelectedGame;
        if (game is null) return;

        var tagIds = new HashSet<int>(game.Tags.Select(t => t.Id));
        var genres = new HashSet<string>(ParseNameList(game.Genres),
            StringComparer.OrdinalIgnoreCase);

        var scored = _allGames
            // «Плохие» игры не рекомендуем — блок у самой плохой игры при этом остаётся.
            .Where(g => g.Id != game.Id && g.Rating != UserRating.Bad)
            .Select(g => new
            {
                Game = g,
                Score = g.Tags.Count(t => tagIds.Contains(t.Id)) * 2
                      + ParseNameList(g.Genres).Count(genres.Contains)
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Game.Title, StringComparer.OrdinalIgnoreCase)
            .Take(6);

        foreach (var x in scored)
            SimilarGames.Add(x.Game);
        OnPropertyChanged(nameof(ShowSimilarGames));
    }

    /// <summary>"a, b , c" -> ["a","b","c"] (пустые отбрасываются).</summary>
    private static string[] ParseNameList(string? input)
        => (input ?? string.Empty).Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Клик по плитке «Похожие игры» — выбрать эту игру в списке.</summary>
    [RelayCommand]
    private void SelectSimilar(Game? game)
    {
        if (game is null) return;
        SelectedGames.Clear();
        SelectedGames.Add(game);
    }

    /// <summary>Клик по чипу тега — фильтровать список по нему; повторный клик снимает.</summary>
    [RelayCommand]
    private void FilterByTag(Tag? tag)
    {
        if (tag is null) return;
        TagFilter = TagFilter?.Id == tag.Id ? null : tag;
    }

    /// <summary>Сброс фильтра по тегу (крестик на индикаторе).</summary>
    [RelayCommand]
    private void ClearTagFilter() => TagFilter = null;

    /// <summary>Клик по «Разработчик» в деталях — фильтр по автору; повторный клик снимает.</summary>
    [RelayCommand]
    private void FilterByAuthor(string? author)
    {
        if (!string.IsNullOrWhiteSpace(author))
            AuthorFilter = AuthorFilter == author ? null : author;
    }

    /// <summary>Клик по «Движок» в деталях — фильтр по движку; повторный клик снимает.</summary>
    [RelayCommand]
    private void FilterByEngine(EngineType? engine) =>
        EngineFilter = EngineFilter == engine ? null : engine;

    /// <summary>Клик по «Статус разработки» в деталях — фильтр; повторный клик снимает.</summary>
    [RelayCommand]
    private void FilterByDevStatus(DevStatus? status) =>
        DevStatusFilter = DevStatusFilter == status ? null : status;

    /// <summary>Клик по жанру в деталях — фильтр; повторный клик снимает.</summary>
    [RelayCommand]
    private void FilterByGenre(string? genre)
    {
        if (!string.IsNullOrWhiteSpace(genre))
            GenreFilter = GenreFilter == genre ? null : genre;
    }

    /// <summary>Сброс фильтра по разработчику.</summary>
    [RelayCommand]
    private void ClearAuthorFilter() => AuthorFilter = null;

    /// <summary>Сброс фильтра по движку.</summary>
    [RelayCommand]
    private void ClearEngineFilter() => EngineFilter = null;

    /// <summary>Сброс фильтра по статусу разработки.</summary>
    [RelayCommand]
    private void ClearDevStatusFilter() => DevStatusFilter = null;

    /// <summary>Сброс фильтра по жанру.</summary>
    [RelayCommand]
    private void ClearGenreFilter() => GenreFilter = null;

    // ---------- Запуск ----------

    private bool CanPlay(Game? game)
    {
        var g = game ?? SelectedGame;
        return g is not null && g.IsInstalled
               && !_runningGameIds.Contains(g.Id) && !_deletingGameIds.Contains(g.Id);
    }

    private void UpdateRunningState()
    {
        IsSelectedGameRunning = SelectedGame is not null && _runningGameIds.Contains(SelectedGame.Id);
        OnPropertyChanged(nameof(PlayButtonText));
        OnPropertyChanged(nameof(PlayDisabledReason));
        PlayCommand.NotifyCanExecuteChanged();
        DeleteGameFilesCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task OpenSettings()
    {
        if (ShowSettingsAsync is not null)
            await ShowSettingsAsync(new SettingsViewModel());
    }

    /// <summary>Окно статистики по всей библиотеке (не по отфильтрованной выдаче).</summary>
    [RelayCommand]
    private async Task OpenStatistics()
    {
        if (ShowStatisticsAsync is not null)
            await ShowStatisticsAsync(new StatisticsViewModel(_allGames)
            {
                NavigateToGame = NavigateToGame,
                NavigateToTag = FilterByTagName,
            });
    }

    /// <summary>Клик по игре в статистике: сбросить фильтры и выбрать её в списке.</summary>
    public void NavigateToGame(Game? game)
    {
        if (game is null) return;
        SearchText = string.Empty;
        StatusFilter = null;
        TagFilter = null;
        AuthorFilter = null;
        EngineFilter = null;
        DevStatusFilter = null;
        GenreFilter = null;
        SelectedGames.Clear();
        SelectedGames.Add(game);
    }

    /// <summary>Клик по тегу в статистике: включить фильтр по тегу с таким именем.</summary>
    private void FilterByTagName(string? name)
    {
        var tag = _allGames
            .SelectMany(g => g.Tags)
            .FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (tag is not null) TagFilter = tag;
    }

    /// <summary>
    /// Запуск игры по движку + учёт наигранного времени.
    /// Живая сессия вынесена в RunSessionAsync — она считает время, чекпоинтит
    /// его в БД и нужна TerminateRunningGamesAsync для ожидания записи.
    /// </summary>
    /// <summary>Пересобирает список вариантов запуска для меню ▾ у «ИГРАТЬ».</summary>
    private void SyncLaunchOptions()
    {
        LaunchOptions.Clear();
        var g = SelectedGame;
        if (g is not null)
        {
            // Корневая папка сезонов — не вариант запуска: в меню не попадает.
            if (!string.IsNullOrWhiteSpace(g.PrimaryPath) && !g.PrimaryIsContainer)
                LaunchOptions.Add(new LaunchOption
                {
                    Label = "Основной",
                    Available = g.TargetExists(g.PrimaryPath)
                });

            var index = 1;
            foreach (var t in g.LaunchTargets.OrderBy(t => t.Id))
            {
                var fallback = Path.GetFileName(t.Path.TrimEnd('\\', '/'));
                LaunchOptions.Add(new LaunchOption
                {
                    Target = t,
                    Label = !string.IsNullOrWhiteSpace(t.Label)
                        ? t.Label
                        : (fallback?.Length > 0 ? fallback : $"Вариант {index}"),
                    Available = g.TargetExists(t.Path)
                });
                index++;
            }
        }
    }

    // AllowConcurrentExecutions: пока идёт одна игра, можно запустить другую.
    // Повторный запуск той же игры по-прежнему не даёт CanPlay (_runningGameIds).
    [RelayCommand(CanExecute = nameof(CanPlay), AllowConcurrentExecutions = true)]
    private async Task Play(Game? game)
    {
        game ??= SelectedGame;
        if (game is null) return;

        // Несколько вариантов у выбранной игры — показываем меню сезонов
        // под кнопкой вместо мгновенного запуска.
        if (ReferenceEquals(game, SelectedGame))
        {
            SyncLaunchOptions();
            if (LaunchOptions.Count > 1)
            {
                // false->true: гарантированно переоткрывает Popup, даже если
                // IsOpen рассинхронизировался после light-dismiss.
                SeasonMenuOpen = false;
                SeasonMenuOpen = true;
                return;
            }
        }

        // Один вариант: основной путь, если жив; иначе первый живой сезон.
        var targetPath = game.TargetExists(game.PrimaryPath)
            ? game.PrimaryPath
            : game.LaunchTargets.FirstOrDefault(t => game.TargetExists(t.Path))?.Path;

        await PlayCore(game, targetPath);
    }

    /// <summary>Запуск конкретного варианта из меню под «ИГРАТЬ».</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PlayOption(LaunchOption? option)
    {
        SeasonMenuOpen = false;
        var game = SelectedGame;
        if (option is null || game is null || !option.Available) return;
        if (_runningGameIds.Contains(game.Id)) return;

        await PlayCore(game, option.Target?.Path ?? game.PrimaryPath);
    }

    private async Task PlayCore(Game game, string? targetPath)
    {
        if (!TryCreateStartInfo(game, targetPath, out var startInfo, out var error))
        {
            ShowError?.Invoke(error);
            return;
        }

        // Фиксируем старт: статус Playing + запись в БД.
        _runningGameIds.Add(game.Id);
        var statusChanged = false;
        if (game.Status == GameStatus.NotStarted)
        {
            game.Status = GameStatus.Playing;
            statusChanged = true;
        }

        OnPropertyChanged(nameof(SelectedGame));
        NotifySelectedStats();
        UpdateRunningState();
        if (statusChanged)
            await SaveStatusAsync(game.Id, game.Status);

        Process? process;
        try
        {
            // ShellExecute на UI-потоке может показать запрос UAC/SmartScreen —
            // это не зависание, сторож подождёт.
            using (HangWatchdog.ExternalCall())
                process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            _runningGameIds.Remove(game.Id);
            UpdateRunningState();
            ShowError?.Invoke($"Не удалось запустить игру:\n{ex.Message}");
            return;
        }

        if (process is null)
        {
            _runningGameIds.Remove(game.Id);
            UpdateRunningState();
            ShowError?.Invoke("Не удалось запустить игру: процесс не был создан.");
            return;
        }

        var session = RunSessionAsync(game, process);
        _runningSessions[game.Id] = session;
        try
        {
            await session;
        }
        finally
        {
            _runningSessions.Remove(game.Id);
        }
    }

    /// <summary>
    /// Живёт, пока процесс игры запущен. Накапливает наигранное время:
    /// - время сна/гибернации/Modern Standby (S0ix) и переводы часов исключаются
    ///   за счёт монотонного счётчика бодрствования HangWatchdog.AwakeMs;
    /// - раз в минуту пишет чекпоинт в БД в фоне (ExecuteUpdateAsync) — краш лаунчера теряет максимум минуту;
    /// - при завершении процесса пишет финальное время и LastPlayed, гарантированно освобождая Process.
    /// </summary>
    private async Task RunSessionAsync(Game game, Process process, bool attached = false,
        DateTime? countFrom = null)
    {
        // Сколько секунд после запуска exe ещё может оказаться пускателем.
        const int LauncherStubSeconds = 30;

        // После перезапуска лаунчера досчитываем секунды с момента последнего чекпоинта
        // прежнего экземпляра; дальше считаем по монотонным «бодрствующим» часам.
        var launchedAtLocal = DateTime.Now;
        var initialCarrySeconds = countFrom is { } from && from <= launchedAtLocal
            ? Math.Max(0, (int)(launchedAtLocal - from).TotalSeconds)
            : 0;
        var startAwakeMs = HangWatchdog.AwakeMs;
        var baseline = game.PlayTimeSeconds;

        // Папка запущенного exe: пускатель и настоящая игра лежат в ней оба.
        string? launchDir = null;
        try
        {
            if (!attached && !string.IsNullOrEmpty(process.StartInfo.FileName))
                launchDir = Path.GetDirectoryName(Path.GetFullPath(process.StartInfo.FileName));
        }
        catch { /* путь не разобрали — пускатель искать не будем */ }

        // Секунды «наиграно» без времени сна ОС и без зависимости от системных часов.
        int Elapsed() => initialCarrySeconds + (int)Math.Max(0, (HangWatchdog.AwakeMs - startAwakeMs) / 1000);

        try
        {
            _runningProcesses[game.Id] = process;
            ScreenshotService.Track(process.Id, game.Id, game.Title);
            // После перезапуска оверлей обычно уже в игре — просто снова с ним говорим.
            // Не нашли (перезапуск пришёлся на саму инъекцию) — внедряем заново:
            // повторная загрузка той же DLL безвредна.
            if (!attached || !OverlayService.Reattach(process.Id))
                OverlayService.InjectAsync(process.Id); // инъекционный оверлей — best-effort

            // Сторож зависаний ведёт свой учёт: если UI-поток повиснет, время запишет он.
            // У подхваченной сессии сразу учитываем секунды, прошедшие с записи прежним экземпляром.
            SessionRegistry.Begin(game.Id, game.Title, process, baseline + Elapsed());
            AppLog.Info($"Игра «{game.Title}» (PID {process.Id}): {(attached ? "учёт подхвачен" : "запущена")}, в БД {baseline} с.");

            for (var hops = 0; ; hops++)
            {
                var waitTask = process.WaitForExitAsync();
                while (!waitTask.IsCompleted)
                {
                    await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromMinutes(1)));
                    if (waitTask.IsCompleted) break;

                    var checkpointSeconds = Math.Max(game.PlayTimeSeconds, baseline + Elapsed());
                    game.PlayTimeSeconds = checkpointSeconds;
                    NotifySelectedStats();
                    try
                    {
                        if (await SavePlayTimeAsync(game.Id, checkpointSeconds))
                            SessionRegistry.Checkpoint(game.Id, checkpointSeconds);
                    }
                    catch { /* чекпоинт не критичен — финальная запись важнее */ }
                }
                await waitTask;

                // Пускатель: запущенный exe вышел почти сразу, а игра идёт в его
                // дочернем процессе (Ren'Py до 7.4 или внешний пускатель). Продолжаем сессию на нём.
                if (attached || launchDir is null || hops >= 3 || Elapsed() > LauncherStubSeconds) break;
                var child = await ProcessTree.FindChildAsync(process.Id, launchedAtLocal.AddSeconds(-10), launchDir);
                if (child is null) break;

                var stubProcess = process;
                var stubPid = stubProcess.Id;
                process = child;
                _runningProcesses[game.Id] = process;
                ScreenshotService.Track(process.Id, game.Id, game.Title);
                ScreenshotService.Untrack(stubPid);
                OverlayService.Untrack(stubPid);
                OverlayService.InjectAsync(process.Id);
                SessionRegistry.Begin(game.Id, game.Title, process, baseline + Elapsed());
                stubProcess.Dispose();
                AppLog.Info($"Игра «{game.Title}»: запущенный exe (PID {stubPid}) оказался пускателем, игра идёт в процессе PID {process.Id}.");
            }

            // Финальный учёт.
            var finalSeconds = Math.Max(game.PlayTimeSeconds, baseline + Elapsed());
            var playedAt = DateTime.Now;
            game.PlayTimeSeconds = finalSeconds;
            game.LastPlayed = playedAt;
            await SavePlayTimeAsync(game.Id, finalSeconds, playedAt);
            AppLog.Info($"Игра «{game.Title}» закрыта: всего {game.PlayTimeSeconds} с.");
        }
        finally
        {
            var finalPid = 0;
            try { finalPid = process.Id; } catch { /* процесс уже освобождён */ }
            SessionRegistry.End(game.Id);
            _runningProcesses.Remove(game.Id);
            if (finalPid != 0)
            {
                ScreenshotService.Untrack(finalPid);
                OverlayService.Untrack(finalPid);
            }
            process.Dispose();
            _runningGameIds.Remove(game.Id);
            UpdateRunningState();
            OnPropertyChanged(nameof(SelectedGame));
            NotifySelectedStats();
        }
    }

    /// <summary>
    /// После перезапуска: продолжить учёт игр, запущенных прежним экземпляром.
    /// Базой служит время, записанное перед перезапуском. Игра, закрывшаяся
    /// как раз во время перезапуска, получает отметку «последний запуск».
    /// </summary>
    public async Task AttachRunningGamesAsync(IEnumerable<AttachedGame> games)
    {
        foreach (var attached in games)
        {
            var game = _allGames.FirstOrDefault(g => g.Id == attached.GameId);
            if (game is null || _runningGameIds.Contains(game.Id)) continue;

            Process? process = null;
            try
            {
                process = Process.GetProcessById(attached.ProcessId);
                // PID мог достаться другому процессу, если игра успела закрыться:
                // игра должна была стартовать раньше, чем случился перезапуск, и раньше
                // своей отметки времени (сессия начинается после запуска процесса).
                var startedUtc = process.StartTime.ToUniversalTime();
                if (process.HasExited
                    || (StartupOptions.Current.RecoveredAtUtc is { } restartedAt && startedUtc > restartedAt)
                    || (attached.CheckpointUtc is { } checkpoint && startedUtc > checkpoint.AddSeconds(2)))
                {
                    process.Dispose();
                    process = null;
                }
            }
            catch
            {
                process?.Dispose();
                process = null; // игры уже нет
            }

            if (process is null)
            {
                // Закрылась, пока лаунчер перезапускался: время уже записано прежним
                // экземпляром, осталось отметить последний запуск.
                var playedAt = DateTime.Now;
                game.LastPlayed = playedAt;
                try { await SaveLastPlayedAsync(game.Id, playedAt); }
                catch { /* не критично */ }
                continue;
            }

            _runningGameIds.Add(game.Id);
            UpdateRunningState();
            AppLog.Info($"После перезапуска: продолжаю учёт «{game.Title}» (PID {process.Id}) с {game.PlayTimeSeconds} с, " +
                        $"отсчёт с {attached.CheckpointUtc?.ToLocalTime():HH:mm:ss}.");
            _ = TrackAttachedGameAsync(game, process, attached.CheckpointUtc?.ToLocalTime());
        }
    }

    private async Task TrackAttachedGameAsync(Game game, Process process, DateTime? countFrom)
    {
        var session = RunSessionAsync(game, process, attached: true, countFrom);
        _runningSessions[game.Id] = session;
        try
        {
            await session;
        }
        catch
        {
            // Запись времени не удалась — как и при обычной сессии, лаунчер не падает.
        }
        finally
        {
            _runningSessions.Remove(game.Id);
        }
    }

    /// <summary>true, пока жива хотя бы одна игра, запущенная через лаунчер.</summary>
    public bool HasRunningGames => _runningGameIds.Count > 0;

    /// <summary>Текст предупреждения для диалога закрытия с учётом числа игр.</summary>
    public string CloseWarningText
    {
        get
        {
            var names = string.Join(", ",
                _allGames.Where(g => _runningGameIds.Contains(g.Id)).Select(g => $"«{g.Title}»"));
            return _runningGameIds.Count == 1
                ? $"Сейчас запущена игра {names}.\nЗавершить её и выйти?"
                : $"Сейчас запущены игры: {names}.\nЗавершить их и выйти?";
        }
    }

    /// <summary>
    /// Завершает все запущенные игры (сначала мягко через CloseMainWindow, чтобы
    /// Ren'Py успел сохранить persistent/сейвы, затем принудительно оставшиеся)
    /// и дожидается записи их наигранного времени в БД с таймаутом.
    /// </summary>
    public async Task TerminateRunningGamesAsync()
    {
        var sessions = _runningSessions.Values.ToList();
        var processes = _runningProcesses.Values.ToList();

        // 1. Мягкое закрытие окна (WM_CLOSE) с ожиданием до 2.8 с.
        var gracefulWaits = new List<Task>(processes.Count);
        foreach (var process in processes)
        {
            try
            {
                if (process.HasExited) continue;
                if (process.CloseMainWindow())
                    gracefulWaits.Add(process.WaitForExitAsync());
            }
            catch { /* процесс мог завершиться или уже быть освобождён */ }
        }

        if (gracefulWaits.Count > 0)
        {
            try
            {
                await Task.WhenAny(Task.WhenAll(gracefulWaits), Task.Delay(TimeSpan.FromMilliseconds(2800)));
            }
            catch { /* ошибки ожидания не мешают завершению */ }
        }

        // 2. Оставшиеся процессы завершаем принудительно вместе с деревом потомков.
        foreach (var process in _runningProcesses.Values.ToList())
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* процесс мог завершиться между проверкой и kill */ }
        }

        // 3. Ожидаем финализации сессий (записи времени в БД), не дольше 5 с.
        if (sessions.Count > 0)
        {
            try
            {
                await Task.WhenAny(Task.WhenAll(sessions), Task.Delay(TimeSpan.FromSeconds(5)));
            }
            catch { /* ошибки сессии не должны мешать выходу */ }
        }
    }

    /// <summary>
    /// Строит ProcessStartInfo под движок игры для конкретного варианта запуска
    /// (targetPath — основной путь или путь сезона, относительный/абсолютный).
    /// Возвращает false + текст ошибки, если путь не задан/не найден.
    /// </summary>
    private static bool TryCreateStartInfo(Game game, string? targetPath, out ProcessStartInfo startInfo, out string error)
    {
        startInfo = null!;
        error = string.Empty;

        if (game.EngineType == EngineType.RenPy_SDK)
        {
            var sdkPath = GetSetting(SettingKeys.RenPySdkPath);
            if (string.IsNullOrWhiteSpace(sdkPath))
            {
                error = "Не задан путь к RenPy SDK.\nОткройте «Настройки» и укажите путь к renpy.exe.";
                return false;
            }

            var sdkAbsolute = PathHelper.ToAbsolute(sdkPath);
            if (!File.Exists(sdkAbsolute))
            {
                error = $"renpy.exe не найден:\n{sdkAbsolute}\nПроверьте путь в настройках.";
                return false;
            }
            if (!sdkAbsolute.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Путь к RenPy SDK должен указывать на исполняемый файл .exe:\n{sdkAbsolute}";
                return false;
            }

            var gameFolder = PathHelper.ToAbsolute(targetPath);
            if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
            {
                error = $"Папка игры не найдена:\n{gameFolder}\nВ ней должна лежать папка game.";
                return false;
            }

            startInfo = new ProcessStartInfo
            {
                FileName = sdkAbsolute,
                WorkingDirectory = Path.GetDirectoryName(sdkAbsolute)!,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(gameFolder.TrimEnd('\\', '/'));
            return true;
        }

        var exe = PathHelper.ToAbsolute(targetPath);
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            var shown = string.IsNullOrWhiteSpace(exe) ? "(путь не задан)" : exe;
            error = $"Исполняемый файл не найден:\n{shown}\nПроверьте путь в свойствах игры.";
            return false;
        }

        startInfo = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = true
        };
        return true;
    }

    private static string GetSetting(string key)
    {
        using var db = new LauncherDbContext();
        return db.AppSettings.Find(key)?.Value ?? string.Empty;
    }

    /// <summary>
    /// Атомарно сохраняет наигранное время (только в большую сторону) и при необходимости LastPlayed
    /// в фоновом потоке без загрузки сущности и без блокировки UI-потока на fsync SQLite.
    /// </summary>
    private static Task<bool> SavePlayTimeAsync(int gameId, int newSeconds, DateTime? lastPlayed = null)
    {
        return Task.Run(async () =>
        {
            // Идёт аварийный перезапуск: время игр уже пишет сторож — не перезаписываем его.
            if (HangWatchdog.RecoveryInProgress) return false;
            await using var db = new LauncherDbContext();
            await db.Games
                .Where(g => g.Id == gameId && g.PlayTimeSeconds < newSeconds)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.PlayTimeSeconds, newSeconds));
            if (lastPlayed is { } played)
            {
                await db.Games
                    .Where(g => g.Id == gameId)
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.LastPlayed, played));
            }
            return true;
        });
    }

    private static Task SaveLastPlayedAsync(int gameId, DateTime playedAt)
    {
        return Task.Run(async () =>
        {
            if (HangWatchdog.RecoveryInProgress) return;
            await using var db = new LauncherDbContext();
            await db.Games
                .Where(g => g.Id == gameId)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.LastPlayed, playedAt));
        });
    }

    private static Task SaveStatusAsync(int gameId, GameStatus status)
    {
        return Task.Run(async () =>
        {
            if (HangWatchdog.RecoveryInProgress) return;
            await using var db = new LauncherDbContext();
            await db.Games
                .Where(g => g.Id == gameId)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.Status, status));
        });
    }

    private static void OpenInExplorer(string path, bool selectFile = false)
    {
        var full = Path.GetFullPath(path);
        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        if (selectFile)
        {
            psi.ArgumentList.Add("/select,");
            psi.ArgumentList.Add(full);
        }
        else
        {
            psi.ArgumentList.Add(full);
        }
        using var _ = Process.Start(psi);
    }

    // ---------- Игры (CRUD) ----------

    /// <summary>Открывает папку с игрой в проводнике (с выделением exe).</summary>
    [RelayCommand]
    private void OpenGameFolder(Game? game)
    {
        if (game is null) return;

        try
        {
            if (game.EngineType == EngineType.RenPy_SDK)
            {
                var folder = PathHelper.ToAbsolute(game.GameFolderPath);
                if (Directory.Exists(folder))
                {
                    OpenInExplorer(folder);
                }
                else
                {
                    ShowError?.Invoke($"Папка игры не найдена:\n{folder}");
                }
                return;
            }

            var exe = PathHelper.ToAbsolute(game.ExecutablePath);
            if (Directory.Exists(exe))
            {
                // Основной путь — корневая папка: открываем её саму.
                OpenInExplorer(exe);
                return;
            }
            var dir = Path.GetDirectoryName(exe);
            if (File.Exists(exe))
            {
                OpenInExplorer(exe, selectFile: true);
            }
            else if (dir is not null && Directory.Exists(dir))
            {
                OpenInExplorer(dir);
            }
            else
            {
                ShowError?.Invoke($"Папка игры не найдена:\n{exe}");
            }
        }
        catch (Exception ex)
        {
            ShowError?.Invoke($"Не удалось открыть папку:\n{ex.Message}");
        }
    }

    /// <summary>Окно-компаньон выбранной игры: заметки, прохождение, подсказки.</summary>
    [RelayCommand]
    private void OpenCompanion(Game? game)
    {
        game ??= SelectedGame;
        if (game is not null) ShowCompanion?.Invoke(game);
    }

    /// <summary>Модель окна-компаньона для игры. Вызывается из UI-потока.</summary>
    public CompanionViewModel CreateCompanion(Game game)
    {
        var gameId = game.Id;
        return new CompanionViewModel(gameId, game.Title, () => RunningPid(gameId),
            game.EngineType is EngineType.RenPy_SDK or EngineType.RenPy_Bundled);
    }

    /// <summary>PID запущенной игры (по Id игры) или null.</summary>
    private int? RunningPid(int gameId)
    {
        if (!_runningProcesses.TryGetValue(gameId, out var process)) return null;
        try { return process.HasExited ? null : process.Id; }
        catch { return null; }
    }

    /// <summary>Игрок выбрал в меню оверлея «Заметки и подсказки» (поток пула).</summary>
    private void OnCompanionRequested(int pid)
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var (gameId, process) in _runningProcesses)
            {
                int id;
                try { id = process.Id; }
                catch { continue; }
                if (id != pid) continue;
                if (_allGames.FirstOrDefault(g => g.Id == gameId) is { } game)
                    ShowCompanion?.Invoke(game);
                return;
            }
        });
    }

    /// <summary>Игры, чьи файлы удаляются прямо сейчас: их нельзя ни запустить, ни удалить повторно.</summary>
    private readonly HashSet<int> _deletingGameIds = new();

    private bool CanDeleteGameFiles(Game? game) =>
        game is not null && game.IsInstalled
        && !_runningGameIds.Contains(game.Id) && !_deletingGameIds.Contains(game.Id);

    /// <summary>
    /// Удаляет файлы игры с диска — папку игры. Запись в библиотеке и всё, что к ней
    /// относится (время, оценка, заметки, прохождения, скриншоты), остаётся: база
    /// не меняется, игра просто становится «не установлена».
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDeleteGameFiles), AllowConcurrentExecutions = true)]
    private async Task DeleteGameFiles(Game? game)
    {
        if (game is null || ShowConfirmAsync is null || !CanDeleteGameFiles(game)) return;

        var folders = GameFiles.Folders(game);
        if (folders.Count == 0)
        {
            RefreshInstalled(game);
            ShowInfo?.Invoke("Файлы игры не найдены — удалять нечего.");
            return;
        }
        foreach (var folder in folders)
        {
            if (GameFiles.WhyNotDeletable(folder, game, _allGames) is not { } reason) continue;
            await ShowConfirmAsync(ConfirmDialogViewModel.Notice(
                "Папку нельзя удалить целиком",
                reason + " Лаунчер такую папку не трогает — удалите файлы игры вручную.",
                folder));
            return;
        }

        var paths = string.Join("\n", folders);
        var dialog = new ConfirmDialogViewModel(
            "Удалить игру с диска?",
            $"Файлы «{game.Title}» будут удалены с диска. Запись в библиотеке останется: время в игре, "
            + "оценка, заметки, прохождения и скриншоты никуда не денутся.",
            "Удалить")
        {
            Detail = paths + "\nсчитаю размер…",
            Note = "Сохранения, которые игра держит в своей папке, удалятся вместе с ней.",
            OptionText = "Удалить сразу, без корзины",
        };
        // Размер считается, пока окно уже открыто; на огромной папке — не дольше нескольких секунд.
        _ = Task.Run(() => GameFiles.Size(folders, TimeSpan.FromSeconds(4))).ContinueWith(
            t => dialog.Detail = paths + "\n" + GameFiles.Describe(t.Result),
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.FromCurrentSynchronizationContext());
        if (!await ShowConfirmAsync(dialog)) return;

        // Пока окно было открыто, игру могли запустить (из трея её не видно, но из меню — да).
        if (_runningGameIds.Contains(game.Id))
        {
            ShowError?.Invoke("Игра запущена — закройте её и повторите.");
            return;
        }

        var permanently = dialog.OptionChecked;
        var owner = WindowHandle?.Invoke() ?? IntPtr.Zero;
        var failed = new List<string>();
        var cancelled = false;
        _deletingGameIds.Add(game.Id);
        UpdateRunningState();
        try
        {
            foreach (var folder in folders)
            {
                var result = await GameFiles.DeleteAsync(folder, permanently, owner);
                if (result == GameFiles.DeleteResult.Failed) failed.Add(folder);
                else if (result == GameFiles.DeleteResult.Cancelled) cancelled = true;
            }
        }
        finally
        {
            _deletingGameIds.Remove(game.Id);
            RefreshInstalled(game);
        }

        if (failed.Count > 0)
            await ShowConfirmAsync(ConfirmDialogViewModel.Notice(
                "Не удалось удалить папку",
                "Возможно, какие-то файлы заняты другой программой — закройте её и повторите. "
                + "Часть файлов могла уже удалиться.",
                string.Join("\n", failed)));
        else if (cancelled)
            ShowInfo?.Invoke("Удаление отменено.");
        else
            ShowInfo?.Invoke(permanently
                ? $"Файлы «{game.Title}» удалены."
                : $"Файлы «{game.Title}» перемещены в корзину.");
        AppLog.Info($"Игра «{game.Title}»: удаление файлов ({(permanently ? "сразу" : "в корзину")}), папок {folders.Count}, "
                    + $"не удалось {failed.Count}{(cancelled ? ", отменено пользователем" : string.Empty)}.");
    }

    /// <summary>
    /// Файлы игры появились или пропали: перепроверить «установлена» и обновить всё,
    /// что от этого зависит, — строку в списке, кнопку «ИГРАТЬ», меню вариантов, детали.
    /// </summary>
    private void RefreshInstalled(Game game)
    {
        game.RefreshInstalled();
        ApplyFilter(rebuildRow: game);
        if (SelectedGame?.Id == game.Id)
        {
            SyncLaunchOptions();
            OnPropertyChanged(nameof(SelectedGameInstalledText));
        }
        UpdateRunningState();
    }

    /// <summary>
    /// Убирает игру из библиотеки (файлы игры на диске не трогает).
    /// </summary>
    [RelayCommand]
    private async Task DeleteGame(Game? game)
    {
        if (game is null || ShowConfirmAsync is null) return;

        // Заметки и прохождения принадлежат записи об игре и удаляются вместе с ней.
        var notes = CompanionStore.HasData(game.Id)
            ? "\nЗаметки и прохождения этой игры тоже будут удалены."
            : string.Empty;
        var confirmed = await ShowConfirmAsync(new ConfirmDialogViewModel(
            "Убрать из библиотеки?",
            $"Убрать «{game.Title}» из библиотеки вместе со временем в игре и оценкой?\nФайлы игры на диске не затрагиваются.{notes}",
            "Убрать"));
        if (!confirmed) return;

        using var db = new LauncherDbContext();
        await db.Games.Where(g => g.Id == game.Id).ExecuteDeleteAsync();

        PathHelper.DeleteImageFile(game.CoverPath);
        PathHelper.DeleteImageFile(game.BackgroundPath);
        PathHelper.DeleteImageFile(game.CardPath);
        CloseCompanion?.Invoke(game.Id);
        CompanionStore.Delete(game.Id);

        _allGames.Remove(game);
        SelectedGames.Remove(game);
        ApplyFilter();
    }

    [RelayCommand]
    private async Task AddGame()
    {
        if (ShowGameEditorAsync is null) return;

        var vm = new AddEditGameViewModel();
        if (await ShowGameEditorAsync(vm) is not { } result) return;

        var game = new Game();
        ApplyDialogToGame(result, game);

        using var db = new LauncherDbContext();
        ApplyTagsToGame(db, result, game);
        db.Games.Add(game);
        db.SaveChanges();

        _allGames.Add(game);
        ApplyFilter();

        SelectedGames.Clear();
        SelectedGames.Add(game);
    }

    [RelayCommand]
    private async Task EditGame(Game? game)
    {
        if (game is null || ShowGameEditorAsync is null) return;

        var vm = new AddEditGameViewModel(game);
        if (await ShowGameEditorAsync(vm) is not { } result) return;

        ApplyDialogToGame(result, game);

        // Сохраняем через отслеживаемую сущность: SetValues копирует только
        // скаляры, а Tags выставляем сами — EF корректно диффит GameTags.
        using var db = new LauncherDbContext();
        var tracked = db.Games
            .Include(g => g.Tags)
            .Include(g => g.LaunchTargets)
            .FirstOrDefault(g => g.Id == game.Id);
        if (tracked is not null)
        {
            db.Entry(tracked).CurrentValues.SetValues(game);
            // SetValues не трогает навигации — варианты запуска пересобираем сами.
            tracked.LaunchTargets.Clear();
            foreach (var t in game.LaunchTargets)
                tracked.LaunchTargets.Add(new LaunchTarget { Label = t.Label, Path = t.Path });
            ApplyTagsToGame(db, result, tracked);
            db.SaveChanges();
            game.Tags = new List<Tag>(tracked.Tags);
        }

        // Game — обычная POCO-модель без уведомлений: строку этой игры в списке
        // пересоздаём, иначе там останутся старые название, обложка и «не установлена».
        ApplyFilter(rebuildRow: game);
        SelectedGames.Clear();
        SelectedGames.Add(game);
    }

    /// <summary>
    /// Точка-оценка в деталях: клик ставит оценку, повторный клик по той же снимает (→ None).
    /// Пишет одно поле в БД без загрузки сущности.
    /// </summary>
    [RelayCommand]
    private void SetRating(string? rating)
    {
        var game = SelectedGame;
        if (game is null || !Enum.TryParse<UserRating>(rating, out var value)) return;

        var next = game.Rating == value ? UserRating.None : value;
        game.Rating = next;
        SelectedRating = next;

        using var db = new LauncherDbContext();
        db.Games.Where(g => g.Id == game.Id)
                .ExecuteUpdate(s => s.SetProperty(g => g.Rating, next));
    }

    /// <summary>Быстрая смена статуса прохождения из контекстного меню —
    /// одно поле в БД, без открытия редактора.</summary>
    public void SetStatus(Game? game, GameStatus status)
    {
        if (game is null || game.Status == status) return;
        game.Status = status;
        if (SelectedGame?.Id == game.Id) NotifySelectedStats();
        using var db = new LauncherDbContext();
        db.Games.Where(g => g.Id == game.Id)
                .ExecuteUpdate(s => s.SetProperty(g => g.Status, status));
    }

    /// <summary>
    /// Превращает чипы тегов диалога в связи Game-Tag: существующие теги
    /// подхватываются из БД одним пакетным запросом (с использованием индекса NOCASE),
    /// новые создаются.
    /// </summary>
    private static void ApplyTagsToGame(LauncherDbContext db, AddEditGameViewModel vm, Game game)
    {
        var wanted = vm.TagChips
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (wanted.Count == 0)
        {
            game.Tags = new List<Tag>();
            return;
        }

        var byName = new Dictionary<string, Tag>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in db.Tags.Local)
            byName.TryAdd(local.Name, local);

        var missing = wanted.Where(n => !byName.ContainsKey(n)).ToList();
        if (missing.Count > 0)
        {
            foreach (var existing in db.Tags.Where(t => missing.Contains(t.Name)).ToList())
                byName.TryAdd(existing.Name, existing);
        }

        var resolved = new List<Tag>(wanted.Count);
        foreach (var name in wanted)
        {
            if (!byName.TryGetValue(name, out var tag))
            {
                tag = new Tag { Name = name };
                db.Tags.Add(tag);
                byName[name] = tag;
            }
            resolved.Add(tag);
        }
        game.Tags = resolved;
    }

    /// <summary>
    /// Переносит данные из VM диалога в сущность:
    /// новые картинки копируются в Images\ (в БД — только имя файла),
    /// путь к игре сохраняется относительным.
    /// </summary>
    private static void ApplyDialogToGame(AddEditGameViewModel vm, Game game)
    {
        game.Title = vm.Title.Trim();
        game.Author = vm.Author.Trim();
        game.Version = vm.Version.Trim();
        game.Description = vm.Description.Trim();
        game.EngineType = vm.SelectedEngine;
        game.Status = vm.SelectedStatus;
        game.DevStatus = vm.SelectedDevStatus;
        game.AddedAt ??= DateTime.Now;
        game.PlayTimeSeconds = Math.Max(0, (int)vm.PlayTimeSeconds);
        game.Genres = string.Join(", ", vm.GenreChips);

        if (Path.IsPathFullyQualified(vm.CoverPath))
        {
            PathHelper.DeleteImageFile(game.CoverPath);
            game.CoverPath = PathHelper.CopyImageToStore(vm.CoverPath);
            PathHelper.DeleteIfTempDownload(vm.CoverPath);
        }
        else if (string.IsNullOrWhiteSpace(vm.CoverPath))
        {
            PathHelper.DeleteImageFile(game.CoverPath);
            game.CoverPath = string.Empty;
        }

        if (Path.IsPathFullyQualified(vm.BackgroundPath))
        {
            PathHelper.DeleteImageFile(game.BackgroundPath);
            game.BackgroundPath = PathHelper.CopyImageToStore(vm.BackgroundPath);
            PathHelper.DeleteIfTempDownload(vm.BackgroundPath);
        }
        else if (string.IsNullOrWhiteSpace(vm.BackgroundPath))
        {
            PathHelper.DeleteImageFile(game.BackgroundPath);
            game.BackgroundPath = string.Empty;
        }

        if (Path.IsPathFullyQualified(vm.CardPath))
        {
            PathHelper.DeleteImageFile(game.CardPath);
            game.CardPath = PathHelper.CopyImageToStore(vm.CardPath);
            PathHelper.DeleteIfTempDownload(vm.CardPath);
        }
        else if (string.IsNullOrWhiteSpace(vm.CardPath))
        {
            PathHelper.DeleteImageFile(game.CardPath);
            game.CardPath = string.Empty;
        }

        var relativeGamePath = PathHelper.ToRelative(vm.GamePath);
        if (vm.SelectedEngine == EngineType.RenPy_SDK)
        {
            game.GameFolderPath = relativeGamePath;
            game.ExecutablePath = string.Empty;
        }
        else
        {
            game.ExecutablePath = relativeGamePath;
            game.GameFolderPath = string.Empty;
        }

        game.SizeBytes = vm.SizeBytes;
        game.LaunchTargets = vm.ExtraTargets
            .Where(t => !string.IsNullOrWhiteSpace(t.Path))
            .Select(t => new LaunchTarget
            {
                Label = t.Label.Trim(),
                Path = PathHelper.ToRelative(t.Path)
            })
            .ToList();
        game.RefreshInstalled();
    }

    // ---------- Данные ----------

    private void LoadData()
    {
        using var db = new LauncherDbContext();
        _allGames.AddRange(db.Games
            .AsNoTracking()
            .AsSplitQuery()
            .Include(g => g.Tags)
            .Include(g => g.LaunchTargets)
            .ToList());
        foreach (var game in _allGames)
            game.RefreshInstalled();
    }

    /// <summary>Задержка поиска: список фильтруется после паузы в наборе, а не на каждую букву.</summary>
    private DispatcherTimer? _searchTimer;

    private void ScheduleSearch()
    {
        if (_searchTimer is null)
        {
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _searchTimer.Tick += (_, _) =>
            {
                _searchTimer.Stop();
                ApplyFilter();
            };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ApplyFilter(Game? rebuildRow = null)
    {
        _searchTimer?.Stop(); // фильтр применяется сейчас — отложенный поиск больше не нужен

        // Запоминаем выбор заранее: если игра пропадёт из списка, ListBox снимет
        // выделение, и синк через SelectedGames обнулит SelectedGame.
        var keep = SelectedGame;

        var filtered = ApplySort(_allGames.Where(MatchesFilters)).ToList();
        UpdateGamesInPlace(filtered, rebuildRow);

        // Выбор сохраняем, если игра осталась в выдаче, иначе — первая.
        // Если выбранная игра та же, ничего не трогаем: правая панель не пересобирается.
        var target = keep is not null && filtered.Contains(keep) ? keep : filtered.FirstOrDefault();
        if (SelectedGames.Count != 1 || !ReferenceEquals(SelectedGames[0], target))
        {
            SelectedGames.Clear();
            if (target is not null)
                SelectedGames.Add(target);
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyStateText));
        OnPropertyChanged(nameof(EmptyStateHint));
    }

    /// <summary>
    /// Приводит Games к нужному списку минимальными правками (вместо Clear и
    /// заполнения заново): строки, которые остались, не пересоздаются, и ListBox
    /// не теряет выделение — при наборе в поиске не «мигает» вся правая панель.
    /// <paramref name="rebuildRow"/> — игра, чью строку надо пересоздать: её поля
    /// поменяли на месте, а Game об изменениях не сообщает.
    /// </summary>
    private void UpdateGamesInPlace(List<Game> target, Game? rebuildRow = null)
    {
        var keep = new HashSet<Game>(target);
        for (var i = Games.Count - 1; i >= 0; i--)
            if (!keep.Contains(Games[i]) || ReferenceEquals(Games[i], rebuildRow))
                Games.RemoveAt(i);

        for (var i = 0; i < target.Count; i++)
        {
            if (i < Games.Count && ReferenceEquals(Games[i], target[i])) continue;
            var existing = Games.IndexOf(target[i]);
            if (existing > i) Games.RemoveAt(existing); // порядок поменялся (другая сортировка)
            Games.Insert(i, target[i]);
        }
    }

    private IEnumerable<Game> ApplySort(IEnumerable<Game> source) => SelectedSort?.Mode switch
    {
        SortMode.TitleDesc => source.OrderByDescending(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
        SortMode.PlayTimeDesc => source.OrderByDescending(g => g.PlayTimeSeconds),
        SortMode.AddedDesc => source.OrderByDescending(g => g.AddedAt ?? DateTime.MinValue),
        _ => source.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
    };

    private bool MatchesFilters(Game game)
    {
        if (StatusFilter is not null && game.Status != StatusFilter.Value)
            return false;
        if (TagFilter is not null && game.Tags.All(t => t.Id != TagFilter.Id))
            return false;
        if (AuthorFilter is not null
            && !string.Equals(game.Author, AuthorFilter, StringComparison.OrdinalIgnoreCase))
            return false;
        if (EngineFilter is not null && game.EngineType != EngineFilter.Value)
            return false;
        if (DevStatusFilter is not null && game.DevStatus != DevStatusFilter.Value)
            return false;
        if (GenreFilter is not null
            && !ParseNameList(game.Genres).Contains(GenreFilter, StringComparer.OrdinalIgnoreCase))
            return false;
        return string.IsNullOrWhiteSpace(SearchText)
            || game.Title.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Вариант запуска в меню ▾ у кнопки «ИГРАТЬ».
/// Target == null — «основной» путь игры; иначе — запись LaunchTargets.
/// </summary>
public sealed class LaunchOption
{
    public LaunchTarget? Target { get; init; }

    public string Label { get; init; } = string.Empty;

    /// <summary>Существуют ли файлы этого варианта на диске.</summary>
    public bool Available { get; init; }
}
