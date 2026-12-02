using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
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

        // Карусель скриншотов: стрелки по краям + горизонтальная прокрутка колесом.
        var shotsScroll = this.FindControl<ScrollViewer>("ShotsScroll");
        if (shotsScroll is not null)
        {
            shotsScroll.ScrollChanged += (_, _) => UpdateShotsNav();
            shotsScroll.PointerWheelChanged += OnShotsWheel;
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
            }
        };
        // Стартовое состояние — окно открывается развёрнутым.
        if (maxIconBox is not null) maxIconBox.IsVisible = WindowState != WindowState.Maximized;
        if (maxIconRestore is not null) maxIconRestore.IsVisible = WindowState == WindowState.Maximized;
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

    /// <summary>Показать окно обратно из трея.</summary>
    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true; // трей-клик: вытаскиваем поверх чужих окон
        Topmost = false;
        Focus();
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
            return;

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

    // Стрелки карусели видны только когда есть куда листать.
    private void UpdateShotsNav()
    {
        var scroll = this.FindControl<ScrollViewer>("ShotsScroll");
        var prev = this.FindControl<Button>("ShotsPrev");
        var next = this.FindControl<Button>("ShotsNext");
        if (scroll is null || prev is null || next is null) return;

        var max = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
        prev.IsVisible = scroll.Offset.X > 1;
        next.IsVisible = scroll.Offset.X < max - 1;
    }

    private void OnShotsPrev(object? sender, RoutedEventArgs e) => ScrollShots(-1);

    private void OnShotsNext(object? sender, RoutedEventArgs e) => ScrollShots(1);

    private void ScrollShots(int direction)
    {
        var scroll = this.FindControl<ScrollViewer>("ShotsScroll");
        if (scroll is null) return;

        var step = Math.Max(250, scroll.Viewport.Width * 0.8);
        var max = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
        scroll.Offset = new Vector(
            Math.Clamp(scroll.Offset.X + direction * step, 0, max),
            scroll.Offset.Y);
    }

    // Колесо мыши над лентой — горизонтальная прокрутка (как в Steam).
    private void OnShotsWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.Delta.Y == 0) return;

        var max = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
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
        var dialog = new AddEditGameWindow { DataContext = vm };
        return await dialog.ShowDialog<bool>(this) ? vm : null;
    }

    private async Task ShowSettingsAsync(SettingsViewModel vm)
    {
        var dialog = new SettingsWindow { DataContext = vm };
        await dialog.ShowDialog(this);
    }

    private async Task ShowStatisticsAsync(StatisticsViewModel vm)
    {
        var dialog = new StatisticsWindow { DataContext = vm };
        await dialog.ShowDialog(this);
    }

    private void ShowError(string message)
    {
        _notifications.Show(new Notification(
            "NovelLauncher", message, NotificationType.Error, System.TimeSpan.FromSeconds(6)));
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
        base.OnClosed(e);
    }
}
