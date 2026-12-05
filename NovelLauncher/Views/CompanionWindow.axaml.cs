using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

/// <summary>
/// Окно-компаньон: небольшое окно поверх игры с заметками, прохождением,
/// подсказками к выборам и переменными. Не модальное и без владельца — иначе
/// сворачивалось бы вместе с главным окном лаунчера.
/// </summary>
public partial class CompanionWindow : Window
{
    /// <summary>«Строка чтения»: на столько ниже верха ставится найденный абзац.</summary>
    private const double GuideContext = 56;

    private readonly DispatcherTimer _positionTimer;
    private readonly DispatcherTimer _guideScrollTimer;
    private readonly DispatcherTimer _aboveTimer;
    private readonly GameWindowKeeper _keeper = new();
    private int _guideScrollSteps;
    private CompanionViewModel? _vm;
    private bool _opened;
    private int _pendingGuideScroll = -1;
    private bool _imageActualSize;

    public CompanionWindow()
    {
        InitializeComponent();
        NotesBox.NewLine = "\n";

        // Место чтения запоминаем не на каждый шаг прокрутки, а когда она остановилась.
        _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _positionTimer.Tick += (_, _) =>
        {
            _positionTimer.Stop();
            ReportGuidePosition();
        };
        GuideScroll.ScrollChanged += (_, _) =>
        {
            _positionTimer.Stop();
            _positionTimer.Start();
        };

        _guideScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _guideScrollTimer.Tick += (_, _) => StepGuideScroll();

        // Закреплённое окно должно быть видно и над игрой во весь экран (как —
        // см. GameWindowKeeper). Проверяем раз в секунду и сразу после ухода фокуса
        // из нашего окна: игра получает его не мгновенно, поэтому дважды.
        _aboveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _aboveTimer.Tick += (_, _) => KeepAboveGame();
        Deactivated += (_, _) =>
        {
            DispatcherTimer.RunOnce(KeepAboveGame, TimeSpan.FromMilliseconds(80));
            DispatcherTimer.RunOnce(KeepAboveGame, TimeSpan.FromMilliseconds(300));
        };

        RestoreBounds();

        Opened += (_, _) =>
        {
            _opened = true;
            _aboveTimer.Start();
            KeepAboveGame();
            _vm?.Start();
            BeginGuideScroll();
            FocusCurrentTab();
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>Игра, для которой сейчас открыто окно.</summary>
    public int? GameId => _vm?.GameId;

    /// <summary>Показывает в окне другую игру (прежняя сохраняет заметки и состояние).</summary>
    public void SetViewModel(CompanionViewModel vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm is not null)
        {
            _keeper.Release(); // окно прежней игры — как было
            ReportGuidePosition();
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Close();
        }

        _vm = vm;
        _pendingGuideScroll = -1;
        vm.PickGuideFilesAsync = PickGuideFilesAsync;
        vm.ReadClipboardAsync = ReadClipboardAsync;
        vm.ConfirmAsync = ConfirmAsync;
        vm.ScrollGuideTo = ScrollGuideTo;
        vm.NotesAppended = OnNotesAppended;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        DataContext = vm;
        if (_opened) vm.Start();
    }

    /// <summary>Окно вызвали из игры или кнопкой: фокус — туда, где удобно продолжить.</summary>
    public void FocusCurrentTab()
    {
        if (_vm is { IsNotesTab: true })
        {
            NotesBox.Focus();
            NotesBox.CaretIndex = NotesBox.Text?.Length ?? 0;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CompanionViewModel.Paragraphs):
                GuideScroll.Offset = default; // новый текст читают с начала (или с запомненного места)
                break;
            case nameof(CompanionViewModel.Tab):
                // Вкладка стала видимой — выполняем отложенную прокрутку прохождения.
                BeginGuideScroll();
                break;
            case nameof(CompanionViewModel.GuideImage):
                _imageActualSize = false;
                ApplyImageMode();
                GuideImageScroll.Offset = default;
                break;
        }
    }

    // ---- услуги окна для модели

    private async Task<IReadOnlyList<string>> PickGuideFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Файл прохождения",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Прохождения: текст, картинки, документы")
                {
                    Patterns = GuideDocument.PickerPatterns
                }
            }
        });
        return files.Select(f => f.TryGetLocalPath()).Where(p => p is not null).Select(p => p!).ToList();
    }

    private async Task<string?> ReadClipboardAsync()
    {
        try
        {
            return Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
        }
        catch
        {
            return null; // буфер занят другой программой
        }
    }

    private Task<bool> ConfirmAsync(string title, string message, string confirmText) =>
        new ConfirmDialogWindow { DataContext = new ConfirmDialogViewModel(title, message, confirmText) }
            .ShowDialog<bool>(this);

    private void OnNotesAppended()
    {
        // После того как привязка обновит текст поля.
        Dispatcher.UIThread.Post(() =>
        {
            NotesBox.Focus();
            NotesBox.CaretIndex = NotesBox.Text?.Length ?? 0;
        }, DispatcherPriority.Loaded);
    }

    // ---- прокрутка прохождения

    /// <summary>
    /// Список абзацев сейчас на экране. Одного IsEffectivelyVisible мало: пока
    /// вкладку ни разу не открывали, список ещё не встроен в окно, а у такого
    /// элемента это свойство по умолчанию «истина».
    /// </summary>
    private bool IsGuideListShown =>
        _vm is { IsGuideTab: true, IsGuideText: true } && GuideList.IsEffectivelyVisible;

    private void ScrollGuideTo(int index)
    {
        _pendingGuideScroll = index;
        BeginGuideScroll();
    }

    /// <summary>
    /// Прокрутка к абзацу идёт в несколько коротких шагов: список показывает
    /// только видимые абзацы, а высоты остальных оценивает приблизительно,
    /// поэтому сразу попасть на нужное место нельзя. Между шагами окно успевает
    /// пересчитать раскладку.
    /// </summary>
    private void BeginGuideScroll()
    {
        _guideScrollSteps = 0;
        _guideScrollTimer.Start();
    }

    private void StepGuideScroll()
    {
        var index = _pendingGuideScroll;
        // Пока вкладка скрыта, абзацев на экране нет — прокрутим, когда её откроют.
        if (index < 0 || !_opened || !IsGuideListShown)
        {
            _guideScrollTimer.Stop();
            return;
        }
        if (index >= GuideList.ItemCount || ++_guideScrollSteps > 15)
        {
            _pendingGuideScroll = -1;
            _guideScrollTimer.Stop();
            return;
        }

        if (GuideList.ContainerFromIndex(index) is not { } container
            || container.TranslatePoint(default, GuideScroll) is not { } point)
        {
            GuideList.ScrollIntoView(index); // абзац ещё не создан — просим список показать его
            return;
        }

        // Абзац создан — ставим его на «строку чтения».
        var max = Math.Max(0, GuideScroll.Extent.Height - GuideScroll.Viewport.Height);
        var target = Math.Clamp(GuideScroll.Offset.Y + point.Y - GuideContext, 0, max);
        if (Math.Abs(target - GuideScroll.Offset.Y) <= 1)
        {
            _pendingGuideScroll = -1;
            _guideScrollTimer.Stop();
            return;
        }
        GuideScroll.Offset = new Vector(GuideScroll.Offset.X, target);
    }

    /// <summary>Сообщает модели абзац, который сейчас на «строке чтения».</summary>
    private void ReportGuidePosition()
    {
        if (_vm is null || !IsGuideListShown) return;
        if (GuideScroll.Offset.Y < 1)
        {
            _vm.SetGuidePosition(0);
            return;
        }

        var best = -1;
        var bestDistance = double.MaxValue;
        foreach (var container in GuideList.GetRealizedContainers())
        {
            if (container.TranslatePoint(default, GuideScroll) is not { } point) continue;
            var top = point.Y;
            var bottom = top + container.Bounds.Height;
            var distance = top <= GuideContext + 1 && bottom > GuideContext + 1
                ? 0
                : Math.Min(Math.Abs(top - GuideContext), Math.Abs(bottom - GuideContext));
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = GuideList.IndexFromContainer(container);
        }
        if (best >= 0) _vm.SetGuidePosition(best);
    }

    private void OnGuideImageTapped(object? sender, TappedEventArgs e)
    {
        _imageActualSize = !_imageActualSize;
        ApplyImageMode();
    }

    private void ApplyImageMode()
    {
        GuideImageScroll.HorizontalScrollBarVisibility =
            _imageActualSize ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        GuideImageView.Stretch = _imageActualSize ? Stretch.None : Stretch.Uniform;
        GuideImageView.HorizontalAlignment =
            _imageActualSize ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
    }

    // ---- клавиатура

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (e.Key)
        {
            case Key.Escape:
                if (GuideCombo.IsDropDownOpen) return; // Esc закрывает список
                var focused = FocusManager?.GetFocusedElement();
                if (ReferenceEquals(focused, GuideSearchBox) && _vm.GuideSearch.Length > 0)
                    _vm.GuideSearch = string.Empty;
                else if (focused is TextBox { DataContext: VarRow row } && row.EditText != row.Value)
                    row.EditText = row.Value;
                else
                    _vm.ReturnToGameCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.F when ctrl:
                if (_vm.IsVarsTab)
                {
                    VarQueryBox.Focus();
                    VarQueryBox.SelectAll();
                }
                else
                {
                    _vm.IsGuideTab = true;
                    Dispatcher.UIThread.Post(() =>
                    {
                        GuideSearchBox.Focus();
                        GuideSearchBox.SelectAll();
                    }, DispatcherPriority.Loaded);
                }
                e.Handled = true;
                break;

            case Key.F3 when _vm.IsGuideTab:
                if (shift) _vm.PrevMatchCommand.Execute(null);
                else _vm.NextMatchCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.D1 when ctrl:
                _vm.IsNotesTab = true;
                e.Handled = true;
                break;
            case Key.D2 when ctrl:
                _vm.IsGuideTab = true;
                e.Handled = true;
                break;
            case Key.D3 when ctrl:
                _vm.IsChoicesTab = true;
                e.Handled = true;
                break;
            case Key.D4 when ctrl:
                _vm.IsVarsTab = true;
                e.Handled = true;
                break;
        }
    }

    private void OnGuideSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _vm.PrevMatchCommand.Execute(null);
        else _vm.NextMatchCommand.Execute(null);
        e.Handled = true;
    }

    private void OnVarQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is null) return;
        _vm.SearchVarsCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>Enter в поле значения — записать его в игру.</summary>
    private void OnVarEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is null || sender is not TextBox { DataContext: VarRow row }) return;
        _vm.ApplyVarCommand.Execute(row);
        e.Handled = true;
    }

    /// <summary>Ушли из поля, не нажав Enter, — правка отменяется: в поле снова значение из игры.</summary>
    private void OnVarEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: VarRow row } && row.EditText != row.Value)
            row.EditText = row.Value;
    }

    // ---- шапка, размер, место на экране

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnPinClicked(object? sender, RoutedEventArgs e)
    {
        Topmost = PinButton.IsChecked == true;
        KeepAboveGame();
    }

    /// <summary>
    /// Закреплённое окно остаётся видно и над игрой во весь экран; когда оно
    /// откреплено, свёрнуто или закрыто, окно игры возвращается к своему размеру.
    /// </summary>
    private void KeepAboveGame()
    {
        if (_opened && Topmost && IsVisible && WindowState != WindowState.Minimized
            && _vm is { GamePid: { } pid } vm
            && TryGetPlatformHandle()?.Handle is { } handle)
        {
            _keeper.Keep(handle, pid, vm.IsRenPyGame);
        }
        else
        {
            _keeper.Release();
        }
    }

    /// <summary>Драг окна за шапку (окно без системной рамки).</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control grip)
            WindowDrag.Begin(this, grip, e);
    }

    // Ручной ресайз, как в главном окне: нативный на окне без рамки сдвигает содержимое.
    private string? _resizeDirection;
    private Control? _resizeGrip;
    private PixelPoint _resizeLastPoint;

    private void OnResizeEdgePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { Tag: string direction } control
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _resizeDirection = direction;
        _resizeGrip = control;
        _resizeLastPoint = this.PointToScreen(e.GetPosition(this));
        control.PointerMoved += OnResizeDragMoved;
        control.PointerReleased += OnResizeDragFinished;
        control.PointerCaptureLost += OnResizeDragLost;
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    private void OnResizeDragMoved(object? sender, PointerEventArgs e)
    {
        if (_resizeDirection is null || _resizeGrip is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            StopResizeDrag();
            return;
        }

        var scaling = RenderScaling;
        var pos = this.PointToScreen(e.GetPosition(this));
        var dx = pos.X - _resizeLastPoint.X;
        var dy = pos.Y - _resizeLastPoint.Y;
        _resizeLastPoint = pos;
        var dir = _resizeDirection;

        if (dir.Contains('E') || dir.Contains('W'))
        {
            var delta = (dir.Contains('E') ? dx : -dx) / scaling;
            var width = Math.Max(MinWidth, Width + delta);
            var grownPx = (int)Math.Round((width - Width) * scaling);
            Width = width;
            if (dir.Contains('W'))
                Position = new PixelPoint(Position.X - grownPx, Position.Y);
        }

        if (dir.Contains('N') || dir.Contains('S'))
        {
            var delta = (dir.Contains('S') ? dy : -dy) / scaling;
            var height = Math.Max(MinHeight, Height + delta);
            var grownPx = (int)Math.Round((height - Height) * scaling);
            Height = height;
            if (dir.Contains('N'))
                Position = new PixelPoint(Position.X, Position.Y - grownPx);
        }
    }

    private void OnResizeDragFinished(object? sender, PointerReleasedEventArgs e) => StopResizeDrag();

    private void OnResizeDragLost(object? sender, PointerCaptureLostEventArgs e) => StopResizeDrag();

    private void StopResizeDrag()
    {
        _resizeDirection = null;
        if (_resizeGrip is null) return;
        _resizeGrip.PointerMoved -= OnResizeDragMoved;
        _resizeGrip.PointerReleased -= OnResizeDragFinished;
        _resizeGrip.PointerCaptureLost -= OnResizeDragLost;
        _resizeGrip = null;
    }

    /// <summary>
    /// Размер, место и «поверх игры» — как в прошлый раз. В первый раз (или если
    /// тот монитор отключён) окно встаёт у правого края основного экрана.
    /// </summary>
    private void RestoreBounds()
    {
        var state = CompanionStore.LoadWindowState();
        PinButton.IsChecked = state.Pinned;
        Topmost = state.Pinned;

        try
        {
            if (state.HasBounds && state.Width >= MinWidth && state.Height >= MinHeight
                && state.Width < 5000 && state.Height < 5000)
            {
                var grip = new PixelPoint(state.X + 40, state.Y + 12); // за шапку можно ухватиться
                if (Screens.All.Any(s => s.WorkingArea.Contains(grip)))
                {
                    Width = state.Width;
                    Height = state.Height;
                    Position = new PixelPoint(state.X, state.Y);
                    return;
                }
            }

            var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
            if (screen is null) return;
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            Height = Math.Max(MinHeight, Math.Min(Height, area.Height / scale - 48));
            Width = Math.Max(MinWidth, Math.Min(Width, area.Width / scale - 48));
            var widthPx = (int)(Width * scale);
            var heightPx = (int)(Height * scale);
            Position = new PixelPoint(
                area.Right - widthPx - (int)(24 * scale),
                area.Y + Math.Max(0, (area.Height - heightPx) / 2));
        }
        catch
        {
            // сведения об экранах недоступны — окно встанет там, где решит система
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        if (WindowState == WindowState.Normal && !double.IsNaN(Width) && !double.IsNaN(Height))
        {
            CompanionStore.SaveWindowState(new CompanionWindowState
            {
                X = Position.X,
                Y = Position.Y,
                Width = Width,
                Height = Height,
                HasBounds = true,
                Pinned = Topmost
            });
        }

        _opened = false;
        _aboveTimer.Stop();
        _keeper.Release();
        _guideScrollTimer.Stop();
        _positionTimer.Stop();
        ReportGuidePosition();
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Close();
        }
    }
}
