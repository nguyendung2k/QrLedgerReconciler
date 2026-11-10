using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace QrLedgerReconciler.ViewModels;

/// <summary>
/// Một phiên làm việc (một dòng trong khung "PHIÊN LÀM VIỆC").
///
/// Phiên là một nhóm các lần chạy chức năng. Trong CÙNG một phiên có thể chạy
/// NHIỀU chức năng cùng lúc: mỗi chức năng là một <see cref="RunTask"/> với
/// trình duyệt, trạng thái, log và kết quả riêng nên thông báo không giẫm lên
/// nhau. Phiên chỉ là khung hiển thị + nhóm thao tác (đóng cả phiên, dừng tất
/// cả tác vụ của phiên); muốn tách nhóm khác thì mở "Phiên mới".
/// </summary>
public sealed class RunSession : INotifyPropertyChanged
{
    public RunSession(int number)
    {
        Number = number;
        DismissCommand = new RelayCommand(ExecuteDismiss, () => CanDismiss);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Người dùng bấm nút đóng phiên.</summary>
    public event EventHandler? DismissRequested;

    /// <summary>Số thứ tự phiên, dùng cho tên hiển thị "Phiên 1", "Phiên 2"...</summary>
    public int Number { get; }

    public string Name => $"Phiên {Number}";

    /// <summary>
    /// Các lần chạy trong phiên này. Tác vụ đã xong vẫn nằm lại để người dùng
    /// xem kết quả cho tới khi bấm nút đóng của chính tác vụ đó.
    /// </summary>
    public ObservableCollection<RunTask> Tasks { get; } = new();

    public bool IsBusy => Tasks.Any(t => t.IsBusy);

    public int ActiveTaskCount => Tasks.Count(t => t.IsBusy);

    public bool HasTasks => Tasks.Count > 0;

    /// <summary>Đóng phiên khi mọi tác vụ trong phiên đã dừng.</summary>
    public bool CanDismiss => !IsBusy;

    /// <summary>Dòng tóm tắt cạnh tên phiên.</summary>
    public string SummaryText
    {
        get
        {
            var running = ActiveTaskCount;
            if (running > 0)
            {
                var finished = Tasks.Count - running;
                return finished > 0
                    ? $"Đang chạy {running} chức năng · {finished} đã xong."
                    : $"Đang chạy {running} chức năng.";
            }

            return Tasks.Count == 0
                ? "Chưa chạy chức năng nào."
                : $"{Tasks.Count} chức năng đã kết thúc.";
        }
    }

    /// <summary>
    /// Đóng phiên ngay khi tác vụ đang chạy cuối cùng kết thúc (dùng cho nút
    /// "Đóng tất cả": phiên đang chạy phải dừng và đóng trình duyệt trước).
    /// </summary>
    public bool CloseWhenFinished { get; set; }

    public ICommand DismissCommand { get; }

    /// <summary>Thêm một lần chạy vào phiên. Lắng nghe để cập nhật tóm tắt + nút.</summary>
    public void AddTask(RunTask task)
    {
        task.PropertyChanged += OnTaskPropertyChanged;

        Tasks.Add(task);
        NotifyTaskSummary();
    }

    /// <summary>
    /// Bỏ một tác vụ đã kết thúc khỏi phiên. Trả false nếu tác vụ đang chạy
    /// (không đóng ngang lúc đang làm việc) hoặc không còn trong phiên.
    /// </summary>
    public bool RemoveTask(RunTask task)
    {
        if (task.IsBusy) return false;

        task.PropertyChanged -= OnTaskPropertyChanged;

        var removed = Tasks.Remove(task);
        if (removed) NotifyTaskSummary();

        return removed;
    }

    /// <summary>Nút "Dừng tất cả phiên" dừng mọi tác vụ đang chạy của phiên này.</summary>
    public void ForceStopFromOutside()
    {
        foreach (var task in Tasks.Where(t => t.IsBusy).ToList())
            task.ForceStopFromOutside();
    }

    /// <summary>Tác vụ đổi trạng thái bận/rảnh → cập nhật tóm tắt của phiên.</summary>
    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(RunTask.IsBusy) or nameof(RunTask.IsPaused))) return;

        NotifyTaskSummary();
    }

    private void NotifyTaskSummary()
    {
        Notify(nameof(IsBusy));
        Notify(nameof(ActiveTaskCount));
        Notify(nameof(HasTasks));
        Notify(nameof(CanDismiss));
        Notify(nameof(SummaryText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ExecuteDismiss() => DismissRequested?.Invoke(this, EventArgs.Empty);

    private void Notify([CallerMemberName] string propertyName = "")
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
