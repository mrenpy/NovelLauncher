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

    /// <summary>
    /// Что именно затронет действие (папки, размер) — отдельным блоком под текстом.
    /// Может прийти позже, когда окно уже открыто (размер папки считается в фоне).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    private string? _detail;

    public bool HasDetail => !string.IsNullOrEmpty(Detail);

    /// <summary>Мелкое примечание под блоком подробностей.</summary>
    public string? Note { get; init; }

    public bool HasNote => !string.IsNullOrEmpty(Note);

    /// <summary>Подпись необязательной галочки (например, «Удалить сразу, без корзины»).</summary>
    public string? OptionText { get; init; }

    public bool HasOption => !string.IsNullOrEmpty(OptionText);

    /// <summary>Отмечена ли галочка <see cref="OptionText"/>.</summary>
    [ObservableProperty]
    private bool _optionChecked;

    /// <summary>Подпись второй кнопки; у окна-сообщения — «Понятно».</summary>
    public string CancelText { get; init; } = "Отмена";

    /// <summary>Окно только сообщает (отказ, ошибка): кнопки действия нет, остаётся одна — закрыть.</summary>
    public bool NoticeOnly { get; init; }

    public bool HasConfirm => !NoticeOnly;

    public ConfirmDialogViewModel(string title, string message, string confirmText = "ОК")
    {
        Title = title;
        Message = message;
        ConfirmText = confirmText;
    }

    /// <summary>
    /// Сообщение, которое должно дождаться человека: длинный текст с путями во всплывающее
    /// уведомление не помещается и через несколько секунд пропадает.
    /// </summary>
    public static ConfirmDialogViewModel Notice(string title, string message, string? detail = null) =>
        new(title, message) { Detail = detail, NoticeOnly = true, CancelText = "Понятно" };

    [RelayCommand]
    private void Confirm() => CloseRequested?.Invoke(this, true);

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
