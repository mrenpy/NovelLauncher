using Avalonia.Controls;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class ConfirmDialogWindow : Window
{
    public ConfirmDialogWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is ConfirmDialogViewModel vm)
            vm.CloseRequested += (_, result) => Close(result);
    }
}
