using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // Сочетание для поля, которое ждёт нажатия, ловим раньше всех: иначе Tab
        // ушёл бы на переход фокуса, Enter — на «Сохранить», Esc — на «Отмена».
        AddHandler(KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnCaptureKeyUp, RoutingStrategies.Tunnel);
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || vm.Capturing == SettingsViewModel.KeyField.None)
            return;
        e.Handled = true;

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            vm.Capturing = SettingsViewModel.KeyField.None;   // передумали
            return;
        }
        Assign(vm, e);
    }

    /// <summary>Print Screen: Windows сообщает только о его отпускании.</summary>
    private void OnCaptureKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.PrintScreen
            || DataContext is not SettingsViewModel vm || vm.Capturing == SettingsViewModel.KeyField.None)
            return;
        e.Handled = true;
        Assign(vm, e);
    }

    private static void Assign(SettingsViewModel vm, KeyEventArgs e)
    {
        // Ctrl, Alt, Shift и Win сами по себе — ещё не сочетание: ждём клавишу.
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None)
            return;

        var mods = e.KeyModifiers;
        vm.AssignKey(vm.Capturing, new HotKey(
            (mods & KeyModifiers.Meta) != 0 ? 0 : HotKey.VkFromKey(e.Key),   // с Win сочетания занимает Windows
            (mods & KeyModifiers.Control) != 0,
            (mods & KeyModifiers.Alt) != 0,
            (mods & KeyModifiers.Shift) != 0));
    }

    /// <summary>Ушли с поля, не нажав сочетание, — оно больше не ждёт.</summary>
    private void OnKeyBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
            vm.Capturing = SettingsViewModel.KeyField.None;
    }

    /// <summary>Драг окна за шапку (окно без системной рамки).</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control grip)
            WindowDrag.Begin(this, grip, e);
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;

        vm.StorageProvider ??= StorageProvider;
        vm.CloseRequested += (_, result) => Close(result);
    }
}
