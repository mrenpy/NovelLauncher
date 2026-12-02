using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace NovelLauncher.ViewModels;

/// <summary>Мини-диалог с одним текстовым полем (например, ввод URL).</summary>
public partial class TextInputViewModel : ViewModelBase
{
    /// <summary>Запрос на закрытие окна. Аргумент — результат (true = подтверждено).</summary>
    public event EventHandler<bool>? CloseRequested;

    public string Title { get; }
    public string Label { get; }
    public string ConfirmText { get; }

    [ObservableProperty]
    private string _text = string.Empty;

    public TextInputViewModel(string title, string label, string confirmText = "ОК")
    {
        Title = title;
        Label = label;
        ConfirmText = confirmText;
    }

    [RelayCommand]
    private void Confirm() => CloseRequested?.Invoke(this, true);

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
