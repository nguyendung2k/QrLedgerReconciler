using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using QrLedgerReconciler.Models;
using QrLedgerReconciler.Services;

namespace QrLedgerReconciler.ViewModels;

/// <summary>
/// Một lần chạy chức năng trong một phiên.
///
/// Nhiều <see cref="RunTask"/> có thể chạy ĐỒNG THỜI trong cùng một
/// <see cref="RunSession"/>: mỗi tác vụ có RunControl, trình duyệt Chrome,
/// trạng thái và kết quả riêng nên thông báo/kết quả không giẫm lên nhau.
/// Tác vụ đã xong vẫn nằm lại trong phiên để người dùng xem kết quả, cho tới
/// khi được tích chọn và đóng bằng nút đóng DUY NHẤT ở đầu khung phiên. Tác vụ
/// đã đóng bị bỏ hẳn khỏi phiên (chiếm lại bộ nhớ và khe profile), không giữ
/// lại dạng ẩn. Không còn nút dừng riêng trên dòng tác vụ: đóng một tác vụ
/// đang chạy nghĩa là dừng ngay rồi xoá (xem MainViewModel.RemoveTaskCompletely).
/// </summary>
public sealed class RunTask : INotifyPropertyChanged
{
    private RunControl? _control;

    public RunTask(
        RunControl control,
        AppFunction function,
        string title,
        string initialStatus)
    {
        _control = control;
        Function = function;
        Title = title;
        StatusText = initialStatus;
        StartedAt = DateTime.Now;

        PauseCommand = new RelayCommand(ExecutePause,
            () => IsBusy && IsPrintFunction && !IsPaused);
        ResumeCommand = new RelayCommand(ExecuteResume,
            () => IsBusy && IsPrintFunction && IsPaused);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppFunction Function { get; }

    /// <summary>Tiêu đề dòng: "Lấy Sổ cái · 2112220".</summary>
    public string Title { get; }

    public DateTime StartedAt { get; }

    public string StartedAtText => StartedAt.ToString("HH:mm:ss");

    /// <summary>
    /// Khe profile Chrome riêng của lần chạy này. Chức năng có thể chạy với
    /// tài khoản khác nên mỗi lần chạy cần profile riêng — Chrome không cho mở
    /// hai persistent context trên cùng một thư mục. MainViewModel trả khe về
    /// pool khi tác vụ bị đóng.
    /// </summary>
    public string? ProfileDirectory { get; set; }

    /// <summary>Điều khiển của lần chạy (null khi đã kết thúc).</summary>
    public RunControl? Control => _control;

    /// <summary>Điều khiển bắt buộc phải có — chỉ dùng bên trong lúc đang chạy.</summary>
    public RunControl ActiveControl =>
        _control ?? throw new InvalidOperationException("Tác vụ chưa bắt đầu chạy.");

    /// <summary>Tác vụ đang chạy.</summary>
    public bool IsBusy => _control is not null;

    /// <summary>
    /// Tác vụ đã bị xoá khỏi phiên (người dùng bấm Đóng). Lúc này operation
    /// không còn được chờ, nhưng cần biết để lần kết thúc đến sau đó không đổi
    /// trạng thái hay ghi log vào một dòng đã không còn hiển thị.
    /// </summary>
    public bool IsClosed { get; private set; }

    /// <summary>MainViewModel đánh dấu tác vụ đã bị xoá khỏi phiên.</summary>
    public void MarkClosed() => IsClosed = true;

    /// <summary>Tạm dừng / Tiếp tục / Kết thúc chỉ có nghĩa với In công nợ.</summary>
    public bool IsPrintFunction => Function == AppFunction.PrintDebtInvoice;

    public bool IsPaused => _control?.IsPaused == true;

    /// <summary>Đóng tác vụ khi đã rảnh — không đóng ngang lúc đang chạy.</summary>
    public bool CanDismiss => !IsBusy;

    private bool _isSelected;

    /// <summary>
    /// Dòng tác vụ được tích để đóng bằng nút đóng duy nhất của phiên. Phiên
    /// theo dõi thay đổi cờ này để bật/tắt nút "Đóng mục đã chọn".
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private string _statusText = string.Empty;
    /// <summary>Dòng trạng thái riêng của tác vụ này (tiến trình → kết quả cuối).</summary>
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private string _logText = string.Empty;
    /// <summary>Lỗi/chi tiết riêng của tác vụ này — hiện đỏ dưới dòng trạng thái.</summary>
    public string LogText
    {
        get => _logText;
        set
        {
            if (_logText == value) return;
            _logText = value;
            Notify();
            Notify(nameof(HasLog));
        }
    }

    public bool HasLog => !string.IsNullOrWhiteSpace(LogText);

    private RunSessionResult? _result;

    /// <summary>Kết quả của riêng lần chạy này.</summary>
    public RunSessionResult? Result => _result;

    public bool HasResult => _result is not null;

    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }

    /// <summary>
    /// Kết quả tóm tắt do chức năng tự đặt (vd "Clear xong 12 khách, 0 lỗi").
    /// Không đặt thì dùng trạng thái kết thúc chung ("Hoàn thành.").
    /// </summary>
    public string? CompletedStatus { get; set; }

    /// <summary>Kết thúc lần chạy: đặt trạng thái cuối và giải phóng RunControl.</summary>
    public void Finish(string finalStatus)
    {
        StatusText = finalStatus;

        var control = _control;
        _control = null;
        control?.Dispose();

        Notify(nameof(Control));
        Notify(nameof(IsBusy));
        Notify(nameof(IsPaused));
        Notify(nameof(CanDismiss));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Service gọi callback này để báo tiến trình của riêng tác vụ này.</summary>
    public void SetStatus(string status) => StatusText = status;

    /// <summary>Ghi một dòng vào log riêng của tác vụ này.</summary>
    public void Log(string message) => LogText = message;

    public void SetResult(RunSessionResult result)
    {
        _result = result;
        Notify(nameof(Result));
        Notify(nameof(HasResult));
    }

    /// <summary>
    /// Dừng ngay tác vụ từ bên ngoài (nút "Đóng" của phiên / "Đóng mục đã
    /// chọn"): huỷ token + đóng trình duyệt của riêng tác vụ này.
    /// Không còn nút Dừng riêng trên dòng tác vụ.
    /// </summary>
    public void ForceStopFromOutside()
    {
        if (_control is null) return;

        StatusText = "Đang dừng ngay...";
        _control.ForceStop();
        CommandManager.InvalidateRequerySuggested();
    }

    private void ExecutePause()
    {
        _control?.Pause();
        Notify(nameof(IsPaused));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ExecuteResume()
    {
        _control?.Resume();
        Notify(nameof(IsPaused));
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(propertyName);
    }

    private void Notify([CallerMemberName] string propertyName = "")
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// Kết quả của một lần chạy. Chỉ chứa dữ liệu, không chứa màu sắc/định dạng UI —
/// XAML dùng DataTrigger trên <see cref="IsMatched"/> để chọn màu chữ.
///
/// Ledger/Qr để null khi tác vụ chỉ lấy một nguồn (Lấy Sổ cái / Lấy QR) — nhờ vậy
/// mỗi dòng chỉ hiện đúng phần dữ liệu nó thật sự thu được, không bị ghép nhầm
/// với kết quả của tác vụ khác.
/// </summary>
public sealed record RunSessionResult(
    decimal? Ledger,
    decimal? Qr,
    DateTime From,
    DateTime To)
{
    public bool HasLedger => Ledger.HasValue;

    public bool HasQr => Qr.HasValue;

    /// <summary>Chỉ tác vụ Đối chiếu mới có đủ hai nguồn để tính chênh lệch.</summary>
    public bool HasDifference => Ledger.HasValue && Qr.HasValue;

    public decimal Difference => (Qr ?? 0m) - (Ledger ?? 0m);

    public bool IsMatched => Difference == 0m;

    public string RangeText => $"Thời gian : {From:dd/MM/yyyy HH:mm} → {To:dd/MM/yyyy HH:mm}";

    public string LedgerText => $"{Ledger ?? 0m:N0} VND";

    public string QrText => $"{Qr ?? 0m:N0} VND";

    public string DifferenceText => $"Chênh lệch : {Difference:N0} VND";
}
