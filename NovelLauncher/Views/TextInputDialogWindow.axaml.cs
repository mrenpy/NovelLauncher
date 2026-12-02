using Avalonia.Controls;
using NovelLauncher.ViewModels;

namespace NovelLauncher.Views;

public partial class TextInputDialogWindow : Window
{
    public TextInputDialogWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is TextInputViewModel vm)
            vm.CloseRequested += (_, result) => Close(result);
    }
}
