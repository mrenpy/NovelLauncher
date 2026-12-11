using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelLauncher.Helpers;
using SkiaSharp;

namespace NovelLauncher.ViewModels;

// Вкладка «Прохождение»: файлы, чтение, поиск, слежение за выбором в игре.
public partial class CompanionViewModel
{
    /// <summary>Шире этого картинку не декодируем: карта на 8000 px съела бы сотни мегабайт.</summary>
    private const int MaxImageWidth = 1800;

    /// <summary>Ограничение площади картинки (4 МП ≈ 16 МБ RGBA): высокие вертикальные схемы не съедят RAM.</summary>
    private const long MaxImagePixels = 4_000_000;

    /// <summary>Столько абзацев подряд считаются одним местом прохождения.</summary>
    private const int FollowWindow = 10;

    private readonly DispatcherTimer _searchTimer;
    private readonly List<int> _matches = new();
    private readonly List<GuideParagraph> _choiceMarks = new();
    private int _matchPos = -1;
    private int _guideLoadId;
    private int _guideTop;
    private CancellationTokenSource? _guideCancel;

    /// <summary>Меню игры, по которому прохождение уже прокручено.</summary>
    private string _followMenu = string.Empty;

    /// <summary>Абзац, к которому привело прошлое слежение: следующий выбор ищем от него.</summary>
    private int _followAnchor;

    public ObservableCollection<GuideFile> Guides { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedGuide), nameof(IsGuideText), nameof(IsGuideImage), nameof(IsGuideOther),
        nameof(IsGuideDocument), nameof(CanOpenOriginal))]
    private GuideFile? _selectedGuide;

    [ObservableProperty]
    private IReadOnlyList<GuideParagraph> _paragraphs = Array.Empty<GuideParagraph>();

    [ObservableProperty]
    private Bitmap? _guideImage;

    [ObservableProperty]
    private bool _guideLoading;

    /// <summary>Документ читается дольше мгновения: показываем, что окно не зависло.</summary>
    [ObservableProperty]
    private bool _guideBusy;

    /// <summary>Сообщение вместо содержимого: не тот формат, не открылся.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGuideMessage))]
    private string _guideMessage = string.Empty;

    /// <summary>Короткое сообщение под кнопками: «в буфере нет текста» и т.п.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGuideNotice))]
    private string _guideNotice = string.Empty;

    [ObservableProperty]
    private string _guideSearch = string.Empty;

    [ObservableProperty]
    private string _guideSearchInfo = string.Empty;

    /// <summary>Прокручивать прохождение к выбору, который сейчас в игре.</summary>
    [ObservableProperty]
    private bool _followChoice;

    [ObservableProperty]
    private string _followInfo = string.Empty;

    public bool HasGuides => Guides.Count > 0;
    public bool HasSelectedGuide => SelectedGuide is not null;
    public bool IsGuideText => SelectedGuide?.Kind == GuideKind.Text;
    public bool IsGuideImage => SelectedGuide?.Kind == GuideKind.Image;
    public bool IsGuideOther => SelectedGuide?.Kind == GuideKind.Other;

    /// <summary>Показан текст из документа (docx, pdf): оригинал с картинками открывается отдельно.</summary>
    public bool IsGuideDocument =>
        SelectedGuide is { Kind: GuideKind.Text } guide && GuideDocument.IsDocument(guide.Path);

    public bool CanOpenOriginal => IsGuideOther || IsGuideDocument;
    public bool HasGuideMessage => GuideMessage.Length > 0;
    public bool HasGuideNotice => GuideNotice.Length > 0;

    private void ReloadGuides(string? select)
    {
        var list = CompanionStore.ListGuides(GameId);
        Guides.Clear();
        foreach (var guide in list) Guides.Add(guide);
        OnPropertyChanged(nameof(HasGuides));
        SelectedGuide = Guides.FirstOrDefault(g => g.Name == select) ?? Guides.FirstOrDefault();
    }

    partial void OnSelectedGuideChanged(GuideFile? value)
    {
        if (_closed) return;
        _state.Guide = value?.Name ?? _state.Guide;
        _ = LoadGuideAsync(value);
    }

    private async Task LoadGuideAsync(GuideFile? file)
    {
        var id = ++_guideLoadId;
        CancelGuideLoad();
        GuideBusy = false;
        _matches.Clear();
        _choiceMarks.Clear();
        _matchPos = -1;
        _guideTop = 0;
        _followMenu = string.Empty;
        _followAnchor = 0;
        GuideSearchInfo = string.Empty;
        FollowInfo = string.Empty;
        GuideMessage = string.Empty;
        Paragraphs = Array.Empty<GuideParagraph>();
        var oldImage = GuideImage;
        GuideImage = null;
        ImageDecoder.DisposeLater(oldImage);

        if (file is null)
        {
            GuideLoading = false;
            UpdatePolling();
            return;
        }
        if (file.Kind == GuideKind.Other)
        {
            GuideLoading = false;
            GuideMessage = "Этот файл нельзя показать прямо здесь — он откроется в своей программе.";
            UpdatePolling();
            return;
        }

        GuideLoading = true;
        try
        {
            if (file.Kind == GuideKind.Text)
            {
                IReadOnlyList<GuideLine> lines;
                if (GuideDocument.IsDocument(file.Path))
                {
                    _guideCancel = new CancellationTokenSource();
                    var cancel = _guideCancel.Token;
                    _ = ShowGuideBusyLater(id);
                    lines = await RunQuietly(() => GuideDocument.Load(file.Path, cancel));
                }
                else
                {
                    lines = await Task.Run(() => GuideDocument.Load(file.Path));
                }
                if (id != _guideLoadId || _closed) return;

                var list = new List<GuideParagraph>(lines.Count);
                foreach (var line in lines) list.Add(new GuideParagraph(line));
                Paragraphs = list;
                if (list.Count == 0) GuideMessage = "В файле нет текста.";

                if (_state.GuidePositions.TryGetValue(file.Name, out var top) && top > 0 && top < list.Count)
                {
                    _guideTop = top;
                    _followAnchor = top;
                    ScrollGuideTo?.Invoke(top);
                }
                if (GuideSearch.Trim().Length > 0) ApplySearch();
            }
            else
            {
                var image = await Task.Run(() => DecodeImage(file.Path));
                if (id != _guideLoadId || _closed)
                {
                    image?.Dispose();
                    return;
                }
                GuideImage = image;
                if (image is null) GuideMessage = "Не удалось открыть картинку.";
            }
        }
        catch (OperationCanceledException)
        {
            // Выбрали другой файл или закрыли окно, не дождавшись.
        }
        catch (GuideReadException ex)
        {
            if (id == _guideLoadId) GuideMessage = ex.Message;
        }
        catch (Exception ex)
        {
            if (id == _guideLoadId) GuideMessage = "Не удалось открыть файл: " + ex.Message;
        }
        finally
        {
            if (id == _guideLoadId)
            {
                GuideLoading = false;
                GuideBusy = false;
                UpdatePolling();
            }
        }
    }

    private void CancelGuideLoad()
    {
        var cancel = _guideCancel;
        _guideCancel = null;
        if (cancel is null) return;
        cancel.Cancel();
        cancel.Dispose();
    }

    private async Task ShowGuideBusyLater(int id)
    {
        await Task.Delay(350);
        if (id == _guideLoadId && GuideLoading && !_closed) GuideBusy = true;
    }

    /// <summary>
    /// Разбор большого PDF занимает секунды работы процессора, а рядом идёт игра:
    /// считаем в отдельном потоке с пониженным приоритетом.
    /// </summary>
    private static Task<T> RunQuietly<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                result.SetResult(work());
            }
            catch (OperationCanceledException)
            {
                result.SetCanceled();
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "Guide reader"
        };
        thread.Start();
        return result.Task;
    }

    private static Bitmap? DecodeImage(string path)
    {
        try
        {
            int width, height;
            using (var codec = SKCodec.Create(path))
            {
                if (codec is null) return null;
                width = codec.Info.Width;
                height = codec.Info.Height;
            }
            if (width <= 0 || height <= 0) return null;

            var targetWidth = Math.Min(width, MaxImageWidth);
            var scaledHeight = (long)Math.Ceiling((double)height * targetWidth / width);
            if ((long)targetWidth * scaledHeight > MaxImagePixels)
            {
                var factor = Math.Sqrt((double)MaxImagePixels / ((long)width * height));
                targetWidth = Math.Min(targetWidth, Math.Max(1, (int)Math.Floor(width * factor)));
            }

            using var stream = File.OpenRead(path);
            return targetWidth < width ? Bitmap.DecodeToWidth(stream, targetWidth) : new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Окно сообщает верхний видимый абзац — место чтения запоминается.</summary>
    public void SetGuidePosition(int index)
    {
        if (index < 0 || SelectedGuide is not { Kind: GuideKind.Text } guide || Paragraphs.Count == 0) return;
        _guideTop = index;
        if (index == 0) _state.GuidePositions.Remove(guide.Name);
        else _state.GuidePositions[guide.Name] = index;
    }

    // ---- файлы

    [RelayCommand]
    private async Task AddGuide()
    {
        if (PickGuideFilesAsync is null) return;
        var files = await PickGuideFilesAsync();
        if (files.Count == 0 || _closed) return;

        GuideNotice = string.Empty;
        string? added = null;
        var skipped = 0;
        foreach (var file in files)
        {
            if (!GuideDocument.IsSupported(file))
            {
                skipped++;
                continue;
            }
            try
            {
                added = await Task.Run(() => CompanionStore.AddGuideFile(GameId, file));
            }
            catch (Exception ex)
            {
                GuideNotice = "Не удалось добавить файл: " + ex.Message;
            }
        }
        if (skipped > 0)
            GuideNotice = "Такие файлы прикрепить нельзя. Подойдут текст, картинки, PDF и документы.";
        if (added is not null) ReloadGuides(Path.GetFileName(added));
    }

    /// <summary>Текст из буфера обмена становится прохождением (в том числе просто ссылка).</summary>
    [RelayCommand]
    private async Task PasteGuide()
    {
        GuideNotice = string.Empty;
        var text = ReadClipboardAsync is null ? null : await ReadClipboardAsync();
        if (_closed) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            GuideNotice = "В буфере обмена нет текста. Скопируйте прохождение или ссылку на него и нажмите ещё раз.";
            return;
        }

        var first = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "Прохождение";
        var title = first;
        if (GuideDocument.IsWebUrl(first) && Uri.TryCreate(first, UriKind.Absolute, out var uri))
            title = uri.Host;
        else if (title.Length > 40)
            title = title[..40].TrimEnd();
        title = title.TrimStart('#', ' ', '-', '*').Trim();

        try
        {
            var path = CompanionStore.AddGuideText(GameId, title, text);
            ReloadGuides(Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            GuideNotice = "Не удалось сохранить текст: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task RemoveGuide()
    {
        if (SelectedGuide is not { } guide) return;
        if (ConfirmAsync is not null && !await ConfirmAsync(
                "Убрать прохождение?",
                $"«{guide.Name}» будет удалён из заметок игры.\nФайл, из которого его добавляли, останется на месте.",
                "Убрать"))
            return;

        CompanionStore.RemoveGuide(guide.Path);
        _state.GuidePositions.Remove(guide.Name);
        _state.Guide = null;
        GuideNotice = string.Empty;
        ReloadGuides(null);
    }

    /// <summary>Открыть прохождение в программе, назначенной в системе.</summary>
    [RelayCommand]
    private void OpenGuideExternally()
    {
        if (SelectedGuide is not { } guide || !GuideDocument.CanOpenExternally(guide.Path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(guide.Path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            GuideNotice = "Не удалось открыть файл: " + ex.Message;
        }
    }

    /// <summary>Ссылка из текста — в браузере по умолчанию.</summary>
    [RelayCommand]
    private void OpenLink(GuideLink? link)
    {
        if (link is null || !GuideDocument.IsWebUrl(link.Url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(link.Url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            GuideNotice = "Не удалось открыть ссылку: " + ex.Message;
        }
    }

    // ---- поиск

    partial void OnGuideSearchChanged(string value)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ApplySearch()
    {
        foreach (var index in _matches)
        {
            if (index >= Paragraphs.Count) continue;
            Paragraphs[index].IsMatch = false;
            Paragraphs[index].IsCurrent = false;
        }
        _matches.Clear();
        _matchPos = -1;

        var query = GuideSearch.Trim();
        if (query.Length == 0 || Paragraphs.Count == 0)
        {
            GuideSearchInfo = string.Empty;
            return;
        }

        for (var i = 0; i < Paragraphs.Count; i++)
        {
            if (!Paragraphs[i].Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
            Paragraphs[i].IsMatch = true;
            _matches.Add(i);
        }
        if (_matches.Count == 0)
        {
            GuideSearchInfo = "не найдено";
            return;
        }

        // Начинаем с первого совпадения от места, где читатель сейчас.
        var start = _matches.FindIndex(i => i >= _guideTop);
        GoToMatch(start < 0 ? 0 : start);
    }

    private void GoToMatch(int position)
    {
        if (_matches.Count == 0) return;
        if (_matchPos >= 0 && _matchPos < _matches.Count)
            Paragraphs[_matches[_matchPos]].IsCurrent = false;
        _matchPos = (position % _matches.Count + _matches.Count) % _matches.Count;
        var index = _matches[_matchPos];
        Paragraphs[index].IsCurrent = true;
        GuideSearchInfo = $"{_matchPos + 1} из {_matches.Count}";
        ScrollGuideTo?.Invoke(index);
    }

    [RelayCommand]
    private void NextMatch()
    {
        if (_searchTimer.IsEnabled)
        {
            _searchTimer.Stop();
            ApplySearch(); // Enter нажали раньше, чем сработал отложенный поиск
            return;
        }
        GoToMatch(_matchPos + 1);
    }

    [RelayCommand]
    private void PrevMatch() => GoToMatch(_matchPos - 1);

    [RelayCommand]
    private void ClearSearch() => GuideSearch = string.Empty;

    // ---- слежение за выбором

    partial void OnFollowChoiceChanged(bool value)
    {
        _state.FollowChoice = value;
        _followMenu = string.Empty;
        if (!value)
        {
            ClearChoiceMarks();
            FollowInfo = string.Empty;
        }
        UpdatePolling();
    }

    /// <summary>Вкладка «Прохождение» открыта: меню в игре сменилось — ищем его в тексте.</summary>
    private async Task FollowMenuAsync(int pid, string menu)
    {
        if (!FollowChoice || Paragraphs.Count == 0 || menu == _followMenu) return;
        if (menu.Length == 0)
        {
            _followMenu = menu;
            FollowInfo = string.Empty;
            return;
        }

        var (code, text) = await AskAsync(pid, "choices");
        if (code < 0 || _closed) return;
        var parsed = ParseChoices(text, spoilers: false);
        if (parsed is null) return;
        FollowGuide(parsed.Value.Menu, parsed.Value.Rows);
    }

    /// <summary>
    /// Ищет в прохождении место, где упомянуты варианты текущего выбора, и
    /// прокручивает к нему. Сравнение — по словам, без регистра и знаков;
    /// берётся участок, где встретилось больше всего вариантов, ближайший
    /// вперёд от прошлого найденного места (прохождение читают по порядку).
    /// </summary>
    private void FollowGuide(string menu, IReadOnlyList<ChoiceRow> rows)
    {
        if (!FollowChoice || Paragraphs.Count == 0 || menu == _followMenu) return;
        _followMenu = menu;
        ClearChoiceMarks();

        var options = new List<string[]>();
        foreach (var row in rows)
        {
            if (row.IsCaption) continue;
            var keys = new[] { row.Text, row.Original }
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => NormalizeKey(t!))
                .Where(k => k.Length > 3)
                .Distinct()
                .ToArray();
            if (keys.Length > 0) options.Add(keys);
            if (options.Count == 30) break;
        }
        if (options.Count == 0)
        {
            FollowInfo = string.Empty;
            return;
        }

        var paragraphs = Paragraphs;
        var hits = new int[paragraphs.Count];       // биты: какие варианты упомянуты в абзаце
        var total = new int[options.Count];         // сколько раз вариант встретился во всём тексте
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var p = paragraphs[i];
            if (p.IsRule) continue;
            var norm = p.Normalized ??= Normalize(p.Text);
            for (var o = 0; o < options.Count; o++)
            {
                foreach (var key in options[o])
                {
                    if (!norm.Contains(key, StringComparison.Ordinal)) continue;
                    hits[i] |= 1 << o;
                    total[o]++;
                    break;
                }
            }
        }

        var bestScore = 0;
        var bestStart = -1;
        var bestMask = 0;
        var forward = false;
        for (var i = 0; i < paragraphs.Count; i++)
        {
            if (hits[i] == 0) continue;             // участок начинается с абзаца с совпадением
            var mask = 0;
            for (var j = i; j < paragraphs.Count && j < i + FollowWindow; j++) mask |= hits[j];
            var score = System.Numerics.BitOperations.PopCount((uint)mask);
            var ahead = i >= _followAnchor;
            // Больше вариантов — лучше; при равенстве — первый участок впереди,
            // а если впереди нет — последний из тех, что позади.
            if (score > bestScore || (score == bestScore && !forward))
            {
                bestScore = score;
                bestStart = i;
                bestMask = mask;
                forward = ahead;
            }
        }

        // Короткие варианты вроде «Да» и «Нет» встречаются где угодно: участку
        // верим, если совпало хотя бы два варианта и текста в них достаточно.
        var weight = 0;
        var distinctive = false;
        for (var o = 0; o < options.Count; o++)
        {
            if ((bestMask & (1 << o)) == 0) continue;
            var length = options[o].Max(k => k.Length) - 2;
            weight += length;
            if (length >= 14 && total[o] <= 3) distinctive = true; // длинный и редкий — хватит и одного
        }
        var enough = (bestScore >= 2 && weight >= 10) || distinctive;
        if (!enough || bestStart < 0)
        {
            FollowInfo = "Этот выбор в прохождении не нашёлся";
            return;
        }

        for (var j = bestStart; j < paragraphs.Count && j < bestStart + FollowWindow; j++)
        {
            if (hits[j] == 0) continue;
            paragraphs[j].IsChoice = true;
            _choiceMarks.Add(paragraphs[j]);
        }
        _followAnchor = bestStart;
        FollowInfo = "Показан выбор, который сейчас в игре";
        ScrollGuideTo?.Invoke(bestStart);
    }

    private void ClearChoiceMarks()
    {
        foreach (var paragraph in _choiceMarks) paragraph.IsChoice = false;
        _choiceMarks.Clear();
    }

    /// <summary>Текст словами через пробел, без регистра и знаков: « пойти в парк ».</summary>
    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length + 2);
        sb.Append(' ');
        var space = true;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                var lower = char.ToLowerInvariant(ch);
                sb.Append(lower == 'ё' ? 'е' : lower);
                space = false;
            }
            else if (!space)
            {
                sb.Append(' ');
                space = true;
            }
        }
        if (!space) sb.Append(' ');
        return sb.ToString();
    }

    /// <summary>Вариант выбора для поиска: первые слова (в прохождениях длинные варианты сокращают).</summary>
    private static string NormalizeKey(string text)
    {
        var norm = Normalize(text);
        var words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 8) norm = " " + string.Join(' ', words.Take(8)) + " ";
        return norm;
    }
}
