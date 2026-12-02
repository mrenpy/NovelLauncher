using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace NovelLauncher.ViewModels;

/// <summary>Простое окно подтверждения действия.</summary>
public partial class ConfirmDialogViewModel : ViewModelBase
{
    /// <summary>Запрос на закрытие окна. Аргумент — ответ пользователя.</summary>
    public event EventHandler<bool>? CloseRequested;

    public string Title { get; }
    public string Message { get; }
    public string ConfirmText { get; }

    public ConfirmDialogViewModel(string title, string message, string confirmText = "ОК")
    {
        Title = title;
        Message = message;
        ConfirmText = confirmText;
    }

    [RelayCommand]
    private void Confirm() => CloseRequested?.Invoke(this, true);

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
