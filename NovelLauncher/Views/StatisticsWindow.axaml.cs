using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NovelLauncher.Helpers;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class StatisticsWindow : Window
{
    public StatisticsWindow()
    {
        InitializeComponent();
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Драг окна за шапку (окно без системной рамки).</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control grip)
            WindowDrag.Begin(this, grip, e);
    }

    /// <summary>
    /// Клик по строке игры/тега: роутим через VM — выбор игры / фильтр
    /// применяются в главном окне, статистика остаётся открытой.
    /// </summary>
    private void OnBarRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BarRow row }
            && DataContext is StatisticsViewModel vm)
            vm.OnRowClicked(row);
    }

    /// <summary>«Показать все/Скрыть» — разворот списка тегов за топ-10.</summary>
    private void OnToggleTagsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is StatisticsViewModel vm)
            vm.ToggleTags();
    }

    /// <summary>«Показать все/Скрыть» — разворот списка игр за топ-10.</summary>
    private void OnToggleGamesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is StatisticsViewModel vm)
            vm.ToggleGames();
    }
}
