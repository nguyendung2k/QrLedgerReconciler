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
/// Ứng dụng luôn có đúng MỘT phiên: phiên chỉ là khung hiển thị + nhóm thao
/// tác, không mở/đóng phiên bằng tay nữa. Trong phiên chạy được NHIỀU chức
/// năng cùng lúc: mỗi chức năng là một <see cref="RunTask"/> với trình duyệt,
/// trạng thái, log và kết quả riêng nên thông báo không giẫm lên nhau.
///
/// Đóng là XOÁ HẲN: tác vụ đã đóng bị bỏ khỏi danh sách và nhả khe profile,
/// không còn giữ trạng thái hay kết quả cũ ở đâu cả. Chỉ CHỨC NĂNG ĐANG ĐƯỢC
/// TÍCH mới đóng được; không tích gì thì nút đóng tắt. Phiên không bao giờ bị
/// xoá — đóng hết chức năng thì phiên trống, sẵn sàng cho lần chạy kế tiếp.
/// </summary>
public sealed class RunSession : INotifyPropertyChanged
{
    public RunSession(int number)
    {
        Number = number;
        CloseSelectedCommand = new RelayCommand(RequestCloseSelected, () => CanCloseSelected);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Người dùng bấm nút đóng duy nhất của phiên.</summary>
    public event EventHandler? CloseSelectedRequested;

    /// <summary>Số thứ tự phiên, dùng cho tên hiển thị "Phiên 1", "Phiên 2"...</summary>
    public int Number { get; }

    public string Name => $"Phiên {Number}";

    /// <summary>
    /// Các lần chạy còn trong phiên này. Tác vụ đã xong vẫn nằm lại để người
    /// dùng xem kết quả cho tới khi được tích chọn và đóng bằng nút "Đóng" của
    /// phiên.
    /// </summary>
    public ObservableCollection<RunTask> Tasks { get; } = new();

    public bool IsBusy => Tasks.Any(t => t.IsBusy);

    public int ActiveTaskCount => Tasks.Count(t => t.IsBusy);

    public bool HasTasks => Tasks.Count > 0;

    /// <summary>
    /// Có ít nhất một chức năng đang được tích. Nút "Đóng" của phiên CHỈ bật
    /// khi có mục được tích — không còn kiểu "không tích gì thì đóng các chức
    /// năng đã xong".
    /// </summary>
    public bool CanCloseSelected => SelectedTaskCount > 0;

    /// <summary>Số chức năng đang tích.</summary>
    public int SelectedTaskCount => Tasks.Count(t => t.IsSelected);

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

    public ICommand CloseSelectedCommand { get; }

    /// <summary>Thêm một lần chạy vào phiên. Lắng nghe để cập nhật tóm tắt + nút.</summary>
    public void AddTask(RunTask task)
    {
        task.PropertyChanged += OnTaskPropertyChanged;

        // Chức năng mới nhất lên đầu danh sách để người dùng thấy ngay cái vừa chạy.
        Tasks.Insert(0, task);
        NotifyTaskSummary();
    }

    /// <summary>
    /// Bỏ một tác vụ đã kết thúc khỏi phiên. Trả false nếu tác vụ đang chạy
    /// (không đóng ngang lúc đang làm việc) hoặc không còn trong phiên.
    /// </summary>
    public bool RemoveTask(RunTask task)
    {
        if (task.IsBusy) return false;

        return DetachTask(task);
    }

    /// <summary>
    /// Bỏ tác vụ khỏi phiên BẤT KỂ đang chạy hay không. MainViewModel đã đánh
    /// dấu tác vụ là đã đóng và buộc dừng nó trước khi gọi, nên nó không còn
    /// cần hiển thị ở đâu nữa.
    /// </summary>
    public bool DetachTask(RunTask task)
    {
        task.PropertyChanged -= OnTaskPropertyChanged;

        var removed = Tasks.Remove(task);
        if (removed) NotifyTaskSummary();

        return removed;
    }

    /// <summary>Dừng ngay mọi tác vụ đang chạy của phiên này.</summary>
    public void ForceStopFromOutside()
    {
        foreach (var task in Tasks.Where(t => t.IsBusy).ToList())
            task.ForceStopFromOutside();
    }

    /// <summary>
    /// Chuyển yêu cầu đóng của dòng phiên tới MainViewModel. Gọi trực tiếp cả
    /// khi CanExecute đang false — an toàn vì MainViewModel tự bỏ qua khi không
    /// còn gì để đóng.
    /// </summary>
    private void RequestCloseSelected() => CloseSelectedRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Tác vụ đổi trạng thái bận/rảnh/được tích → cập nhật tóm tắt của phiên
    /// (nút đóng và số mục đã chọn dựa vào đó).
    /// </summary>
    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (
            nameof(RunTask.IsBusy) or
            nameof(RunTask.IsPaused) or
            nameof(RunTask.CanDismiss) or
            nameof(RunTask.IsSelected))) return;

        NotifyTaskSummary();
    }

    /// <summary>
    /// Phát lại các property suy ra từ danh sách tác vụ. Dùng khi MainViewModel
    /// vừa thêm/bớt tác vụ mà không đi qua AddTask/RemoveTask của phiên.
    /// </summary>
    public void RefreshTaskSummary() => NotifyTaskSummary();

    /// <summary>Bỏ tích mọi mục sau khi đã đóng (nút đóng đã làm xong việc).</summary>
    public void ClearSelection()
    {
        foreach (var task in Tasks)
            task.IsSelected = false;
    }

    private void NotifyTaskSummary()
    {
        Notify(nameof(IsBusy));
        Notify(nameof(ActiveTaskCount));
        Notify(nameof(HasTasks));
        Notify(nameof(CanCloseSelected));
        Notify(nameof(SelectedTaskCount));
        Notify(nameof(SummaryText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void Notify([CallerMemberName] string propertyName = "")
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
