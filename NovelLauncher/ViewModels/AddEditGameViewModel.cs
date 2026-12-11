using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using NovelLauncher.Data;
using NovelLauncher.Helpers;
using NovelLauncher.Models;

namespace NovelLauncher.ViewModels;

/// <summary>Строка редактора для дополнительного варианта запуска.</summary>
public partial class LaunchTargetItemVm : ObservableObject
{
    [ObservableProperty]
    private string _label = string.Empty;

    [ObservableProperty]
    private string _path = string.Empty;
}

public partial class AddEditGameViewModel : ViewModelBase
{
    private const long MaxImageDownloadBytes = 20L * 1024 * 1024;
    private static readonly HttpClient Http = CreateHttpClient();
    private readonly List<string> _tempDownloads = new();
    private bool _saved;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NovelLauncher/1.0");
        return client;
    }

    /// <summary>Выставляется из View (окно владеет IStorageProvider).</summary>
    public IStorageProvider? StorageProvider { get; set; }

    /// <summary>Диалог ввода URL. Выставляется из View.</summary>
    public Func<Task<string?>>? AskUrlAsync { get; set; }

    /// <summary>Показ сообщения об ошибке. Выставляется из View.</summary>
    public Action<string>? ShowError { get; set; }

    /// <summary>Запрос на закрытие окна. Аргумент — результат (true = сохранить).</summary>
    public event EventHandler<bool>? CloseRequested;

    [ObservableProperty]
    private string _windowTitle = "Добавить игру";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyPropertyChangedFor(nameof(SaveHint))]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _author = string.Empty;

    [ObservableProperty]
    private string _version = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private EngineType _selectedEngine = EngineType.Other;

    [ObservableProperty]
    private GameStatus _selectedStatus = GameStatus.NotStarted;

    [ObservableProperty]
    private DevStatus _selectedDevStatus = DevStatus.Finished;

    /// <summary>Имя файла в Images\ или абсолютный путь к новой картинке.</summary>
    [ObservableProperty]
    private string _coverPath = string.Empty;

    [ObservableProperty]
    private string _backgroundPath = string.Empty;

    /// <summary>Карточка 9:10 для плиток «Похожие игры».</summary>
    [ObservableProperty]
    private string _cardPath = string.Empty;

    /// <summary>Абсолютный путь к .exe или к папке игры (RenPy_SDK).</summary>
    [ObservableProperty]
    private string _gamePath = string.Empty;

    /// <summary>Дополнительные варианты запуска (сезоны/эпизоды).</summary>
    public ObservableCollection<LaunchTargetItemVm> ExtraTargets { get; } = new();

    /// <summary>Чипы жанров — сохраняются в Game.Genres через запятую.</summary>
    public ObservableCollection<string> GenreChips { get; } = new();

    /// <summary>Чипы тегов по именам — сохраняются связями с таблицей Tag.</summary>
    public ObservableCollection<string> TagChips { get; } = new();

    /// <summary>Все теги из БД — автодополнение.</summary>
    public ObservableCollection<Tag> AllTags { get; } = new();

    /// <summary>Все жанры, встречавшиеся в библиотеке — автодополнение.</summary>
    public ObservableCollection<string> AllGenres { get; } = new();

    [ObservableProperty]
    private string _newTagText = string.Empty;

    [ObservableProperty]
    private string _newGenreText = string.Empty;

    /// <summary>Наигранное время напрямую в секундах (для переноса старых баз).</summary>
    [ObservableProperty]
    private decimal _playTimeSeconds;

    /// <summary>Идёт скачивание картинки по URL.</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>Размер файлов игры в байтах. 0 = ещё не вычислялся.</summary>
    [ObservableProperty]
    private long _sizeBytes;

    /// <summary>Идёт подсчёт размера папки.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ComputeSizeCommand))]
    private bool _isComputingSize;

    [ObservableProperty]
    private bool _isRenPySdk;

    public EngineType[] EngineTypes { get; } = Enum.GetValues<EngineType>();

    public GameStatus[] GameStatuses { get; } = Enum.GetValues<GameStatus>();

    public DevStatus[] DevStatuses { get; } = Enum.GetValues<DevStatus>();

    public string GamePathLabel => IsRenPySdk
        ? "Папка игры (внутри — папка game) или корень сезонов"
        : "Файл игры (.exe) или корневая папка сезонов";

    /// <summary>Подпись у кнопки подсчёта размера.</summary>
    public string SizeText => SizeBytes > 0
        ? PathHelper.FormatSize(SizeBytes)
        : "не вычислен";

    partial void OnSizeBytesChanged(long value) =>
        OnPropertyChanged(nameof(SizeText));

    public AddEditGameViewModel()
    {
        // Источники автодополнения — сразу из БД.
        using var db = new LauncherDbContext();
        foreach (var tag in db.Tags.AsNoTracking().OrderBy(t => t.Name).ToList())
            AllTags.Add(tag);
        foreach (var genre in db.Games.AsNoTracking().Select(g => g.Genres).AsEnumerable()
                                .SelectMany(ParseNames)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .OrderBy(x => x))
            AllGenres.Add(genre);
    }

    /// <summary>Конструктор для редактирования существующей игры.</summary>
    public AddEditGameViewModel(Game game) : this()
    {
        WindowTitle = "Редактировать игру";
        Title = game.Title;
        Author = game.Author;
        Version = game.Version;
        Description = game.Description;
        SelectedEngine = game.EngineType;
        SelectedStatus = game.Status;
        SelectedDevStatus = game.DevStatus;
        CoverPath = game.CoverPath;
        BackgroundPath = game.BackgroundPath;
        CardPath = game.CardPath;
        foreach (var genre in ParseNames(game.Genres))
            GenreChips.Add(genre);
        foreach (var tag in game.Tags.OrderBy(t => t.Name))
            TagChips.Add(tag.Name);
        GamePath = PathHelper.ToAbsolute(
            game.EngineType == EngineType.RenPy_SDK ? game.GameFolderPath : game.ExecutablePath);
        PlayTimeSeconds = game.PlayTimeSeconds;
        SizeBytes = game.SizeBytes;
        foreach (var t in game.LaunchTargets.OrderBy(t => t.Id))
            ExtraTargets.Add(new LaunchTargetItemVm
            {
                Label = t.Label,
                Path = PathHelper.ToAbsolute(t.Path)
            });
    }

    partial void OnSelectedEngineChanged(EngineType value)
    {
        IsRenPySdk = value == EngineType.RenPy_SDK;
        OnPropertyChanged(nameof(GamePathLabel));
    }

    /// <summary>Добавляет тег(и) из поля ввода; запятая разделяет несколько.</summary>
    [RelayCommand]
    private void AddTagChip()
    {
        foreach (var name in ParseNames(NewTagText))
            if (TagChips.All(t => !t.Equals(name, StringComparison.OrdinalIgnoreCase)))
                TagChips.Add(name);
        NewTagText = string.Empty;

        // Чипы держим в алфавитном порядке, а не в порядке добавления.
        var sorted = TagChips.OrderBy(t => t).ToList();
        TagChips.Clear();
        foreach (var t in sorted) TagChips.Add(t);
    }

    [RelayCommand]
    private void RemoveTagChip(string? name)
    {
        if (name is not null) TagChips.Remove(name);
    }

    /// <summary>Добавляет жанр(ы) из поля ввода; запятая разделяет несколько.</summary>
    [RelayCommand]
    private void AddGenreChip()
    {
        foreach (var name in ParseNames(NewGenreText))
            if (GenreChips.All(g => !g.Equals(name, StringComparison.OrdinalIgnoreCase)))
                GenreChips.Add(name);
        NewGenreText = string.Empty;
    }

    [RelayCommand]
    private void RemoveGenreChip(string? name)
    {
        if (name is not null) GenreChips.Remove(name);
    }

    /// <summary>"a, b , c" -> ["a","b","c"] (пустые отбрасываются).</summary>
    private static string[] ParseNames(string? input)
        => (input ?? string.Empty).Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [RelayCommand]
    private async Task BrowseCover()
    {
        if (await PickFileAsync(FilePickerFilters.Images, "Выберите обложку") is { } path)
            CoverPath = path;
    }

    [RelayCommand]
    private async Task BrowseBackground()
    {
        if (await PickFileAsync(FilePickerFilters.Images, "Выберите фон") is { } path)
            BackgroundPath = path;
    }

    /// <summary>Для RenPy_SDK выбираем папку, для остальных движков — .exe.</summary>
    [RelayCommand]
    private async Task BrowseGame()
    {
        if (StorageProvider is null) return;

        if (IsRenPySdk)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку игры (внутри — папка game)",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } folder)
                GamePath = folder;
        }
        else if (await PickFileAsync(FilePickerFilters.Exe, "Выберите .exe игры", includeAll: true) is { } path)
        {
            GamePath = path;
        }
    }

    /// <summary>
    /// Выбор корневой папки как основного пути (для exe-движков):
    /// сезонная игра — корень, внутри которого подпапки сезонов.
    /// </summary>
    [RelayCommand]
    private async Task BrowseGameFolder()
    {
        if (StorageProvider is null) return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите корневую папку игры (сезоны/файлы)",
            AllowMultiple = false
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } folder)
            GamePath = folder;
    }

    [RelayCommand]
    private async Task BrowseCard()
    {
        if (await PickFileAsync(FilePickerFilters.Images, "Выберите карточку (9:10)") is { } path)
            CardPath = path;
    }

    /// <summary>Скачивает карточку по URL во временный файл.</summary>
    [RelayCommand]
    private async Task CardFromUrl()
    {
        if (await DownloadImageFromUrlAsync() is { } path)
            CardPath = path;
    }

    /// <summary>Скачивает обложку по URL во временный файл — дальше путь обычный.</summary>
    [RelayCommand]
    private async Task CoverFromUrl()
    {
        if (await DownloadImageFromUrlAsync() is { } path)
            CoverPath = path;
    }

    /// <summary>Скачивает фон по URL во временный файл.</summary>
    [RelayCommand]
    private async Task BackgroundFromUrl()
    {
        if (await DownloadImageFromUrlAsync() is { } path)
            BackgroundPath = path;
    }

    /// <summary>Добавляет пустую строку дополнительного варианта запуска.</summary>
    [RelayCommand]
    private void AddTarget() => ExtraTargets.Add(new LaunchTargetItemVm());

    /// <summary>Очистка картинок крестиком на превью в медиа-вкладке.</summary>
    [RelayCommand] private void ClearCover() => CoverPath = string.Empty;
    [RelayCommand] private void ClearBackground() => BackgroundPath = string.Empty;
    [RelayCommand] private void ClearCard() => CardPath = string.Empty;

    [RelayCommand]
    private void RemoveTarget(LaunchTargetItemVm? item)
    {
        if (item is not null) ExtraTargets.Remove(item);
    }

    /// <summary>Выбор пути для дополнительного варианта — по тем же правилам движка.</summary>
    [RelayCommand]
    private async Task BrowseTarget(LaunchTargetItemVm? item)
    {
        if (item is null || StorageProvider is null) return;

        if (IsRenPySdk)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку варианта (внутри — папка game)",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } folder)
                item.Path = folder;
        }
        else if (await PickFileAsync(FilePickerFilters.Exe, "Выберите .exe варианта", includeAll: true) is { } path)
        {
            item.Path = path;
        }
    }

    /// <summary>
    /// Разово считает размер папки игры (для .exe — её родительской папки)
    /// плюс всех дополнительных вариантов. Несуществующие папки пропускаются.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanComputeSize))]
    private async Task ComputeSize()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddGameDir(dirs, GamePath);
        foreach (var t in ExtraTargets)
            AddGameDir(dirs, t.Path);
        dirs.RemoveWhere(d => !Directory.Exists(d));

        // Папка, лежащая внутри другой, уже покрыта ею — считаем только корни.
        var roots = dirs.Where(d => !dirs.Any(o =>
                !o.Equals(d, StringComparison.OrdinalIgnoreCase)
                && d.StartsWith(o.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                                StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (roots.Count == 0)
        {
            ShowError?.Invoke("Папки игры не найдены — размер посчитать нельзя.");
            return;
        }

        IsComputingSize = true;
        try
        {
            var measure = await Task.Run(() => GameFiles.Size(roots, TimeSpan.FromSeconds(15)));
            if (measure.Bytes > 0)
                SizeBytes = measure.Bytes;
        }
        finally
        {
            IsComputingSize = false;
        }
    }

    /// <summary>
    /// Папка игры по пути варианта: существующая папка — сама (корень сезонов),
    /// для .exe — родительская.
    /// </summary>
    private void AddGameDir(HashSet<string> dirs, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var dir = (IsRenPySdk || Directory.Exists(path))
            ? path
            : Path.GetDirectoryName(path) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(dir)) dirs.Add(dir);
    }

    private bool CanComputeSize() => !IsComputingSize;

    /// <summary>
    /// Спрашивает URL, качает картинку во временный файл (префикс nl_)
    /// и возвращает его путь. Ошибки — уведомлением, не падением.
    /// </summary>
    private async Task<string?> DownloadImageFromUrlAsync()
    {
        if (AskUrlAsync is null) return null;

        var url = await AskUrlAsync();
        if (string.IsNullOrWhiteSpace(url)) return null;

        var trimmedUrl = url.Trim();
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ShowError?.Invoke("Поддерживаются только ссылки http:// и https://.");
            return null;
        }

        IsBusy = true;
        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > MaxImageDownloadBytes)
            {
                ShowError?.Invoke("Изображение слишком большое (максимум 20 МБ).");
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var memory = new MemoryStream();
            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                totalRead += read;
                if (totalRead > MaxImageDownloadBytes)
                {
                    ShowError?.Invoke("Изображение слишком большое (максимум 20 МБ).");
                    return null;
                }
                memory.Write(buffer, 0, read);
            }

            var bytes = memory.ToArray();
            var extension = DetectImageExtension(bytes);
            if (extension is null)
            {
                ShowError?.Invoke("По ссылке нет изображения или формат не поддерживается.");
                return null;
            }

            var tempPath = Path.Combine(Path.GetTempPath(), $"nl_{Guid.NewGuid():N}{extension}");
            await File.WriteAllBytesAsync(tempPath, bytes);
            _tempDownloads.Add(tempPath);
            return tempPath;
        }
        catch (TaskCanceledException)
        {
            ShowError?.Invoke("Превышено время ожидания загрузки изображения (15 с).");
            return null;
        }
        catch (Exception ex)
        {
            ShowError?.Invoke($"Не удалось скачать изображение:\n{ex.Message}");
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Расширение строго по magic bytes (без доверия расширению в URL).</summary>
    private static string? DetectImageExtension(byte[] bytes)
    {
        if (bytes.Length < 12) return null;

        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg"; // JPEG
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return ".png"; // PNG
        if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38
            && (bytes[4] == 0x37 || bytes[4] == 0x39) && bytes[5] == 0x61)
            return ".gif"; // GIF87a / GIF89a
        if (bytes[0] == 0x42 && bytes[1] == 0x4D)
            return ".bmp"; // BMP
        if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return ".webp"; // RIFF....WEBP

        return null;
    }

    /// <summary>
    /// Удаляет временные файлы nl_*, скачанные в ходе редактирования.
    /// При отмене удаляются все; при сохранении — только заменённые/очищенные
    /// (выбранные удалит MainViewModel после копирования в Images\).
    /// </summary>
    public void CleanupTempDownloads()
    {
        foreach (var path in _tempDownloads)
        {
            if (_saved
                && (string.Equals(path, CoverPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(path, BackgroundPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(path, CardPath, StringComparison.OrdinalIgnoreCase)))
                continue;
            PathHelper.DeleteIfTempDownload(path);
        }
        _tempDownloads.Clear();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        _saved = true;
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);

    private bool CanSave => !string.IsNullOrWhiteSpace(Title);

    /// <summary>Подсказка на неактивной «Сохранить»; null, когда сохранить можно.</summary>
    public string? SaveHint => CanSave ? null : "Введите название игры";

    private async Task<string?> PickFileAsync(FilePickerFileType filter, string title, bool includeAll = false)
    {
        if (StorageProvider is null) return null;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = includeAll ? new[] { filter, FilePickerFileTypes.All } : new[] { filter }
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }
}
