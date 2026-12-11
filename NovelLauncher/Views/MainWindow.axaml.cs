using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using NovelLauncher.Helpers;
using NovelLauncher.Models;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class MainWindow : Window
{
    private readonly WindowNotificationManager _notifications;

    public MainWindow()
    {
        InitializeComponent();
        _notifications = new WindowNotificationManager(this)
        {
            Position = NotificationPosition.BottomRight,
            MaxItems = 4
        };
        DataContextChanged += OnDataContextChanged;

        // Вернувшись из игры/проводника — подхватываем новые скриншоты.
        Activated += (_, _) =>
            (DataContext as MainViewModel)?.SyncScreenshots();

        // Страховка поверх привязки SelectedItems:
        // если Avalonia не использует нашу коллекцию как хранилище выделения,
        // синхронизируем её сами.
        var listBox = this.FindControl<ListBox>("GamesListBox");
        if (listBox is not null)
            listBox.SelectionChanged += OnGamesSelectionChanged;

        // Карусель скриншотов: стрелки по краям + горизонтальная прокрутка колесом
        // и ленивая загрузка/освобождение миниатюр по виртуализации контейнеров.
        var shotsScroll = this.FindControl<ScrollViewer>("ShotsScroll");
        if (shotsScroll is not null)
        {
            shotsScroll.ScrollChanged += (_, _) => UpdateShotsNav();
            shotsScroll.PointerWheelChanged += OnShotsWheel;
        }
        var shotsList = this.FindControl<ItemsControl>("ShotsList");
        if (shotsList is not null)
        {
            shotsList.ContainerPrepared += (_, e) =>
            {
                if (e.Container.DataContext is ScreenshotItem item && DataContext is MainViewModel vm)
                {
                    item.IsRealized = true;
                    vm.EnsureScreenshotThumbnail(item);
                }
            };
            shotsList.ContainerClearing += (_, e) =>
            {
                if (e.Container.DataContext is ScreenshotItem item)
                {
                    item.IsRealized = false;
                    item.ReleaseThumbnail();
                }
            };
        }

        // Иконка максимизации и активность resize-грипов следят за состоянием окна.
        var maxIconBox = this.FindControl<Border>("MaxIconBox");
        var maxIconRestore = this.FindControl<Grid>("MaxIconRestore");
        var grips = this.FindControl<Panel>("ResizeGrips");
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                if (maxIconBox is not null)
                    maxIconBox.IsVisible = WindowState != WindowState.Maximized;
                if (maxIconRestore is not null)
                    maxIconRestore.IsVisible = WindowState == WindowState.Maximized;
                if (grips is not null)
                    grips.IsHitTestVisible = WindowState != WindowState.Maximized;

                // Окно, впервые показанное свёрнутым (после перезапуска), Windows
                // разворачивает из панели задач в «обычное» — возвращаем как было.
                if (_maximizeOnFirstRestore
                    && e.GetOldValue<WindowState>() == WindowState.Minimized
                    && WindowState == WindowState.Normal)
                {
                    _maximizeOnFirstRestore = false;
                    WindowState = WindowState.Maximized;
                    return;
                }
                if (WindowState != WindowState.Minimized)
                    _lastShownState = WindowState;
            }
        };
        // Положение и размер обычного окна — чтобы вернуть их после перезапуска.
        PositionChanged += (_, _) => RememberNormalBounds();
        SizeChanged += (_, _) => RememberNormalBounds();
        // Стартовое состояние — окно открывается развёрнутым.
        if (maxIconBox is not null) maxIconBox.IsVisible = WindowState != WindowState.Maximized;
        if (maxIconRestore is not null) maxIconRestore.IsVisible = WindowState == WindowState.Maximized;

        // Ресайз-грипы обходят полосу кнопок окна (она прижата к правому верхнему углу).
        if (this.FindControl<StackPanel>("WindowButtons") is { } windowButtons)
            windowButtons.SizeChanged += (_, e) => UpdateGripInsets(e.NewSize);

        // Размер области фона, экран и масштаб -> ViewModel (под них декодируется
        // и размывается арт, считаются рамки миниатюр). Первый раз — когда окно
        // открылось: до этого Avalonia раскладывает его в 1280×720, ещё не развёрнутым.
        // Дальше — с задержкой, чтобы при ресайзе мышью не пересчитывать на каждом шаге.
        _viewportTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _viewportTimer.Tick += (_, _) =>
        {
            _viewportTimer.Stop();
            PushBackgroundViewport();
        };
        Opened += (_, _) =>
        {
            _opened = true;
            _viewportTimer.Stop();
            PushBackgroundViewport();

            // Сторожу зависаний: хэндл окна (проверка WM_NULL, состояние без UI-потока)
            // и снимок того, как вернуть окно после перезапуска.
            if (TryGetPlatformHandle()?.Handle is { } hwnd)
                Helpers.HangWatchdog.SetMainWindow(hwnd);
            Helpers.HangWatchdog.SnapshotProvider = () =>
                new Helpers.HangWatchdog.WindowSnapshot(CurrentStartState, RestoreState, NormalBounds);
        };
        if (this.FindControl<Grid>("BackgroundLayer") is { } backgroundLayer)
            backgroundLayer.SizeChanged += (_, _) =>
            {
                UpdateBlurMask(); // маска — сразу, она дешёвая
                ScheduleViewportPush();
            };
        // Переезд на другой монитор / смена DPI без изменения размера в DIP.
        PositionChanged += (_, _) => ScheduleViewportPush();
        ScalingChanged += (_, _) => ScheduleViewportPush();
    }

    private bool _opened;

    private readonly DispatcherTimer _viewportTimer;

    private void ScheduleViewportPush()
    {
        if (!_opened) return;
        _viewportTimer.Stop();
        _viewportTimer.Start();
    }

    private void PushBackgroundViewport()
    {
        if (DataContext is not MainViewModel vm
            || this.FindControl<Grid>("BackgroundLayer") is not { } layer)
            return;

        var size = layer.Bounds.Size;
        if (size.Width < 1 || size.Height < 1) return; // свёрнуто/ещё не размещено

        // Пикселей на DIP для миниатюр: DPI × масштаб Viewbox (эталон разметки 1440 DIP),
        // но не меньше DPI — те же рамки используют окна без Viewbox (редактор, статистика).
        var scaling = RenderScaling;
        var viewboxScale = this.FindControl<Viewbox>("ContentViewbox") is { Bounds.Width: > 0 } viewbox
            ? viewbox.Bounds.Width / 1440.0
            : 1.0;
        Helpers.ThumbnailCache.DisplayScale = scaling * Math.Max(1.0, viewboxScale);

        // Декодируем под весь экран (а не под текущее окно), чтобы при
        // разворачивании не перечитывать файл; но не меньше самого окна.
        var screen = (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.Bounds.Size;
        var box = new PixelSize(
            Math.Max(screen?.Width ?? 0, (int)Math.Ceiling(size.Width * scaling)),
            Math.Max(screen?.Height ?? 0, (int)Math.Ceiling(size.Height * scaling)));

        vm.SetBackgroundViewport(size, box);
    }

    /// <summary>
    /// Геометрия маски размытого слоя — как была с живым BlurEffect Radius=48.
    /// Avalonia растягивала область маски на поля эффекта: ceil(48)+1 = 49 DIP
    /// с каждой стороны, поэтому градиент 55%→100% шёл от 0.55·(H+98)−49 до H+49.
    /// Без эффекта поля нет — пересчитываем точки, чтобы картинка не изменилась.
    /// </summary>
    private void UpdateBlurMask()
    {
        // Высота берётся у слоя: Image без картинки имеет нулевой размер,
        // а с картинкой (Stretch=Fill) занимает слой целиком.
        if (this.FindControl<Image>("BlurLayerImage") is not { OpacityMask: LinearGradientBrush mask }
            || this.FindControl<Grid>("BackgroundLayer") is not { } layer)
            return;
        var h = layer.Bounds.Height;
        if (h < 1) return;

        const double pad = 49;
        mask.StartPoint = new RelativePoint(0.5, (0.55 * (h + 2 * pad) - pad) / h, RelativeUnit.Relative);
        mask.EndPoint = new RelativePoint(0.5, (h + pad) / h, RelativeUnit.Relative);
    }

    // Ручной драг окна вместо BeginMoveDrag: нативный move на окне без рамки
    // сдвигает окно на высоту «скрытой» шапки. Даблклик — развернуть/свернуть.
    private Control? _moveGrip;
    private PixelPoint _moveLastPoint;

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || sender is not Control control)
            return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (WindowState == WindowState.Maximized) return;

        _moveGrip = control;
        _moveLastPoint = this.PointToScreen(e.GetPosition(this));
        control.PointerMoved += OnMoveDragMoved;
        control.PointerReleased += OnMoveDragFinished;
        control.PointerCaptureLost += OnMoveDragLost;
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    private void OnMoveDragMoved(object? sender, PointerEventArgs e)
    {
        if (_moveGrip is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            StopMoveDrag();
            return;
        }

        var pos = this.PointToScreen(e.GetPosition(this));
        Position = new PixelPoint(
            Position.X + pos.X - _moveLastPoint.X,
            Position.Y + pos.Y - _moveLastPoint.Y);
        _moveLastPoint = pos;
    }

    private void OnMoveDragFinished(object? sender, PointerReleasedEventArgs e) => StopMoveDrag();

    private void OnMoveDragLost(object? sender, PointerCaptureLostEventArgs e) => StopMoveDrag();

    private void StopMoveDrag()
    {
        if (_moveGrip is not null)
        {
            _moveGrip.PointerMoved -= OnMoveDragMoved;
            _moveGrip.PointerReleased -= OnMoveDragFinished;
            _moveGrip.PointerCaptureLost -= OnMoveDragLost;
            _moveGrip = null;
        }
    }

    /// <summary>
    /// Верхний и правый грипы не заходят на кнопки окна: «Закрыть» занимает
    /// правый верхний угол, и клик по её краю иначе начинал бы ресайз.
    /// Правый край начинается сразу под полосой кнопок.
    /// </summary>
    private void UpdateGripInsets(Size buttons)
    {
        if (this.FindControl<Border>("GripNorth") is { } north)
            north.Margin = new Thickness(0, 0, buttons.Width, 0);
        if (this.FindControl<Border>("GripEast") is { } east)
            east.Margin = new Thickness(0, buttons.Height, 0, 0);
    }

    // Ручной ресайз вместо BeginResizeDrag: на окне без системной рамки
    // нативный ресайз сдвигает весь контент вниз на высоту «скрытой» шапки,
    // поэтому меняем Width/Height/Position сами по движению указателя.
    private string? _resizeDirection;
    private Control? _resizeGrip;
    private PixelPoint _resizeLastPoint;

    private void OnResizeEdgePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState == WindowState.Maximized
            || sender is not Control { Tag: string dir } control
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _resizeDirection = dir;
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
            var dW = (dir.Contains('E') ? dx : -dx) / scaling;
            var newW = Math.Max(MinWidth, Width + dW);
            var grownPx = (int)Math.Round((newW - Width) * scaling);
            Width = newW;
            if (dir.Contains('W'))
                Position = new PixelPoint(Position.X - grownPx, Position.Y);
        }

        if (dir.Contains('N') || dir.Contains('S'))
        {
            var dH = (dir.Contains('S') ? dy : -dy) / scaling;
            var newH = Math.Max(MinHeight, Height + dH);
            var grownPx = (int)Math.Round((newH - Height) * scaling);
            Height = newH;
            if (dir.Contains('N'))
                Position = new PixelPoint(Position.X, Position.Y - grownPx);
        }
    }

    private void OnResizeDragFinished(object? sender, PointerReleasedEventArgs e) => StopResizeDrag();

    private void OnResizeDragLost(object? sender, PointerCaptureLostEventArgs e) => StopResizeDrag();

    private void StopResizeDrag()
    {
        _resizeDirection = null;
        if (_resizeGrip is not null)
        {
            _resizeGrip.PointerMoved -= OnResizeDragMoved;
            _resizeGrip.PointerReleased -= OnResizeDragFinished;
            _resizeGrip.PointerCaptureLost -= OnResizeDragLost;
            _resizeGrip = null;
        }
    }

    private void OnMinimizeClicked(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeClicked(object? sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    /// <summary>Крестик окна — сворачиваем в трей (перехват в OnClosing).</summary>
    private void OnExitClicked(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Меню «Файл → Выход» — реальный выход с подтверждением.</summary>
    private void OnRealExitClicked(object? sender, RoutedEventArgs e) => RequestRealExit();

    /// <summary>Каким окно было до сворачивания — в такое и возвращаем.</summary>
    private WindowState _lastShownState = WindowState.Maximized;

    /// <summary>Показать окно обратно из трея.</summary>
    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _lastShownState;
        Activate();
        Topmost = true; // трей-клик: вытаскиваем поверх чужих окон
        Topmost = false;
        Focus();
    }

    /// <summary>Состояние окна сейчас — чтобы после перезапуска вернуть его таким же.</summary>
    public Helpers.StartWindowState CurrentStartState =>
        !IsVisible ? Helpers.StartWindowState.Hidden
        : WindowState switch
        {
            WindowState.Minimized => Helpers.StartWindowState.Minimized,
            WindowState.Maximized => Helpers.StartWindowState.Maximized,
            _ => Helpers.StartWindowState.Normal,
        };

    /// <summary>Каким окно вернётся из свёрнутого/трея — для перезапуска.</summary>
    public Helpers.StartWindowState RestoreState =>
        _lastShownState == WindowState.Normal ? Helpers.StartWindowState.Normal : Helpers.StartWindowState.Maximized;

    /// <summary>Положение и размер окна в обычном состоянии (последние известные).</summary>
    public Helpers.WindowBounds? NormalBounds => _normalBounds;

    private Helpers.WindowBounds? _normalBounds;
    private bool _maximizeOnFirstRestore;

    private void RememberNormalBounds()
    {
        if (IsVisible && WindowState == WindowState.Normal && Width > 0 && Height > 0
            && !double.IsNaN(Width) && !double.IsNaN(Height))
            _normalBounds = new Helpers.WindowBounds(Position.X, Position.Y, Width, Height);
    }

    /// <summary>
    /// Применить стартовое состояние после перезапуска из-за сбоя отрисовки.
    /// Вызывать до показа окна. Окно появляется без активации — не выдёргивает
    /// из игры, которая могла идти поверх лаунчера. «В трее» — показывается
    /// свёрнутым и сразу прячется.
    /// </summary>
    public void ApplyStartState(Helpers.StartupOptions options)
    {
        if (options.RecoveredFromPid is null) return; // обычный запуск — как в разметке

        ShowActivated = false;
        Opened += RestoreActivationOnFirstOpen;

        if (options.NormalBounds is { } b)
        {
            Width = Math.Max(MinWidth, b.Width);
            Height = Math.Max(MinHeight, b.Height);
            Position = new PixelPoint(b.X, b.Y);
            _normalBounds = b;
        }

        var restore = options.RestoreTo == Helpers.StartWindowState.Normal
            ? WindowState.Normal
            : WindowState.Maximized;
        switch (options.Window)
        {
            case Helpers.StartWindowState.Hidden:
                WindowState = WindowState.Minimized;
                _lastShownState = restore;
                Opened += HideOnFirstOpen;
                break;
            case Helpers.StartWindowState.Minimized:
                WindowState = WindowState.Minimized;
                _lastShownState = restore;
                _maximizeOnFirstRestore = restore == WindowState.Maximized;
                break;
            case Helpers.StartWindowState.Normal:
                WindowState = WindowState.Normal;
                _lastShownState = WindowState.Normal;
                break;
            default:
                WindowState = WindowState.Maximized;
                break;
        }
    }

    private void RestoreActivationOnFirstOpen(object? sender, EventArgs e)
    {
        Opened -= RestoreActivationOnFirstOpen;
        ShowActivated = true; // дальше — как обычно: «Открыть» из трея поднимает окно
    }

    private void HideOnFirstOpen(object? sender, EventArgs e)
    {
        Opened -= HideOnFirstOpen;
        Hide();
    }

    /// <summary>Реальный выход (меню трея «Выход» или «Файл → Выход»).</summary>
    public void RequestRealExit()
    {
        _realExit = true;
        RestoreFromTray(); // подтверждающий диалог должен иметь видимого владельца
        Close();
    }

    // Закрытие при запущенной игре: отменяем и спрашиваем —
    // «да» убивает игру, дожидается записи времени и закрывает окно.
    private bool _realExit;
    private bool _exitConfirmed;
    private bool _exitDialogOpen;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // Обычное закрытие окна — сворачиваемся в трей, приложение живёт.
        if (!_realExit)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (_exitConfirmed || _exitDialogOpen
            || DataContext is not MainViewModel vm || !vm.HasRunningGames)
        {
            // Окно действительно закрывается — дальше выход приложения.
            Helpers.HangWatchdog.BeginExit();
            return;
        }

        e.Cancel = true;
        _ = ConfirmExitAsync(vm);
    }

    private async Task ConfirmExitAsync(MainViewModel vm)
    {
        _exitDialogOpen = true;
        bool ok;
        try
        {
            ok = await ShowConfirmAsync(new ConfirmDialogViewModel(
                "Закрыть лаунчер?", vm.CloseWarningText, "Завершить и выйти"));
        }
        finally
        {
            _exitDialogOpen = false;
        }

        if (!ok || _exitConfirmed)
        {
            // Отказались — возвращаем поведение «крестик = в трей».
            if (!ok) _realExit = false;
            return;
        }

        _exitConfirmed = true;
        await vm.TerminateRunningGamesAsync();
        Close();
    }

    // У каждого элемента ленты правый Margin=10 DIP вместо StackPanel.Spacing —
    // вычитаем этот замыкающий отступ из Extent, чтобы прокрутка и стрелки совпадали с краем последней миниатюры.
    private static double ShotsMaxOffset(ScrollViewer scroll) =>
        Math.Max(0, scroll.Extent.Width - 10 - scroll.Viewport.Width);

    // Стрелки карусели видны только когда есть куда листать.
    private void UpdateShotsNav()
    {
        var scroll = this.FindControl<ScrollViewer>("ShotsScroll");
        var prev = this.FindControl<Button>("ShotsPrev");
        var next = this.FindControl<Button>("ShotsNext");
        if (scroll is null || prev is null || next is null) return;

        var max = ShotsMaxOffset(scroll);
        prev.IsVisible = scroll.Offset.X > 1;
        next.IsVisible = scroll.Offset.X < max - 1;
    }

    private void OnShotsPrev(object? sender, RoutedEventArgs e) => ScrollShots(-1);

    private void OnShotsNext(object? sender, RoutedEventArgs e) => ScrollShots(1);

    private void ScrollShots(int direction)
    {
        var scroll = this.FindControl<ScrollViewer>("ShotsScroll");
        if (scroll is null) return;

        // Ровно одна страница: три миниатюры 206 DIP + три промежутка по 10.
        const double step = 3 * (206 + 10);
        var max = ShotsMaxOffset(scroll);
        scroll.Offset = new Vector(
            Math.Clamp(scroll.Offset.X + direction * step, 0, max),
            scroll.Offset.Y);
    }

    // Колесо мыши над лентой — горизонтальная прокрутка (как в Steam).
    private void OnShotsWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.Delta.Y == 0) return;

        var max = ShotsMaxOffset(scroll);
        scroll.Offset = new Vector(
            Math.Clamp(scroll.Offset.X - e.Delta.Y * 140, 0, max),
            scroll.Offset.Y);
        e.Handled = true;
    }

    /// <summary>Пункт подменю «Статус»: Tag = имя GameStatus, DataContext = Game строки.</summary>
    private void OnSetStatusClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string name, DataContext: Game game }
            && Enum.TryParse<GameStatus>(name, out var status)
            && DataContext is MainViewModel vm)
            vm.SetStatus(game, status);
    }

    private void OnGamesSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox listBox || DataContext is not MainViewModel vm) return;
        if (listBox.SelectedItems is null
            || ReferenceEquals(listBox.SelectedItems, vm.SelectedGames)) return;

        var items = listBox.SelectedItems.Cast<Game>().ToList();
        vm.SelectedGames.Clear();
        foreach (var game in items)
            vm.SelectedGames.Add(game);
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        vm.ShowGameEditorAsync = ShowGameEditorAsync;
        vm.ShowSettingsAsync = ShowSettingsAsync;
        vm.ShowStatisticsAsync = ShowStatisticsAsync;
        vm.ShowConfirmAsync = ShowConfirmAsync;
        vm.ShowError = ShowError;
        vm.ShowInfo = ShowInfo;
        vm.ShowScreenshotToast = ShowScreenshotToast;
        vm.ShowCompanion = ShowCompanion;
        vm.CloseCompanion = CloseCompanion;
        vm.WindowHandle = () => TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (_opened) PushBackgroundViewport();
    }

    /// <summary>
    /// Оверлей-тост поверх окна игры: topmost-окно в правом нижнем углу
    /// прямоугольника игры (или рабочей области — если координаты «экранные»).
    /// </summary>
    private void ShowScreenshotToast(string filePath, System.Drawing.Rectangle gameRect)
    {
        var toast = new ShotToastWindow(filePath);
        toast.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = toast.DesiredSize;
        if (size.Width <= 0 || size.Height <= 0)
            size = new Size(280, 70);

        var screen = Screens.ScreenFromPoint(new PixelPoint(
            gameRect.X + gameRect.Width / 2,
            gameRect.Y + gameRect.Height / 2)) ?? Screens.Primary;
        var wa = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);

        var px = Math.Clamp(gameRect.X + gameRect.Width - (int)size.Width - 20,
            wa.X, Math.Max(wa.X, wa.Right - (int)size.Width));
        var py = Math.Clamp(gameRect.Y + gameRect.Height - (int)size.Height - 20,
            wa.Y, Math.Max(wa.Y, wa.Bottom - (int)size.Height));
        toast.Position = new PixelPoint(px, py);
        toast.Show();
    }

    private async Task<bool> ShowConfirmAsync(ConfirmDialogViewModel vm)
    {
        var dialog = new ConfirmDialogWindow { DataContext = vm };
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task<AddEditGameViewModel?> ShowGameEditorAsync(AddEditGameViewModel vm)
    {
        var dialog = new AddEditGameWindow { DataContext = vm }.FitHeightToOwnerScreen(this);
        return await dialog.ShowDialog<bool>(this) ? vm : null;
    }

    private async Task ShowSettingsAsync(SettingsViewModel vm)
    {
        var dialog = new SettingsWindow { DataContext = vm };
        await dialog.ShowDialog(this);
    }

    private async Task ShowStatisticsAsync(StatisticsViewModel vm)
    {
        var dialog = new StatisticsWindow { DataContext = vm }.FitHeightToOwnerScreen(this);
        await dialog.ShowDialog(this);
    }

    /// <summary>Окно-компаньон — одно на лаунчер; для другой игры оно переключается.</summary>
    private CompanionWindow? _companion;

    /// <summary>
    /// Показывает окно-компаньон игры. Окно без владельца: игрок вызывает его
    /// из игры, когда главное окно лаунчера свёрнуто или спрятано в трей.
    /// </summary>
    private void ShowCompanion(Game game)
    {
        if (DataContext is not MainViewModel vm) return;

        if (_companion is null)
        {
            var window = new CompanionWindow();
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_companion, window)) _companion = null;
            };
            _companion = window;
        }
        if (_companion.GameId != game.Id)
            _companion.SetViewModel(vm.CreateCompanion(game));

        if (!_companion.IsVisible) _companion.Show();
        if (_companion.WindowState == WindowState.Minimized)
            _companion.WindowState = WindowState.Normal;
        _companion.Activate();
        _companion.FocusCurrentTab();
    }

    /// <summary>Игру удалили — её окно-компаньон закрывается.</summary>
    private void CloseCompanion(int gameId)
    {
        if (_companion is { } window && window.GameId == gameId) window.Close();
    }

    private void ShowError(string message)
    {
        _notifications.Show(new Notification(
            "Ошибка", message, NotificationType.Error, System.TimeSpan.FromSeconds(6)));
    }

    private void ShowInfo(string message)
    {
        _notifications.Show(new Notification(
            "NovelLauncher", message, NotificationType.Information, System.TimeSpan.FromSeconds(3)));
    }

    /// <summary>Окно реально закрывается — снимаем глобальный хук клавиатуры.</summary>
    protected override void OnClosed(EventArgs e)
    {
        Helpers.ScreenshotService.Shutdown();
        // Без этого приложение осталось бы жить ради одного окна-компаньона.
        _companion?.Close();
        base.OnClosed(e);
    }
}
