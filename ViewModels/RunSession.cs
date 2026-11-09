using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using QrLedgerReconciler.Models;
using QrLedgerReconciler.Services;

namespace QrLedgerReconciler.ViewModels;

/// <summary>
/// Một phiên làm việc (một dòng trong khung "PHIÊN LÀM VIỆC").
///
/// Phiên là một "làn" chạy độc lập: có thư mục profile Chrome riêng và chạy các
/// chức năng được bấm Bắt đầu trong lúc phiên đang được chọn. Muốn chạy song
/// song thì mở thêm phiên mới — mỗi phiên chỉ chạy một chức năng tại một thời
/// điểm. Phiên chạy xong vẫn nằm lại để giữ kết quả cho tới khi người dùng đóng
/// hoặc mở phiên mới.
/// </summary>
public sealed class RunSession : INotifyPropertyChanged
{
    private RunControl? _control;
    private AppFunction? _currentFunction;

    public RunSession(int number)
    {
        Number = number;

        PauseCommand = new RelayCommand(ExecutePause,
            () => IsBusy && IsPrintFunction && !IsPaused);
        ResumeCommand = new RelayCommand(ExecuteResume,
            () => IsBusy && IsPrintFunction && IsPaused);
        StopCommand = new RelayCommand(ExecuteStop,
            () => IsBusy && IsPrintFunction);
        ForceStopCommand = new RelayCommand(ExecuteForceStop, () => IsBusy);
        DismissCommand = new RelayCommand(ExecuteDismiss, () => CanDismiss);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Người dùng bấm nút đóng phiên.</summary>
    public event EventHandler? DismissRequested;

    /// <summary>Số thứ tự phiên, dùng cho tên hiển thị "Phiên 1", "Phiên 2"...</summary>
    public int Number { get; }

    public string Name => $"Phiên {Number}";

    /// <summary>
    /// Thư mục profile Chrome riêng của phiên. MainViewModel giữ khe profile này
    /// suốt đời phiên (mọi chức năng chạy trong phiên dùng chung cookie đăng
    /// nhập) và trả khe về pool khi phiên bị đóng.
    /// </summary>
    public string? ProfileDirectory { get; set; }

    /// <summary>Điều khiển của lần chạy hiện tại (null khi phiên đang rảnh).</summary>
    public RunControl? Control => _control;

    /// <summary>Điều khiển bắt buộc phải có — chỉ dùng bên trong lúc phiên đang chạy.</summary>
    public RunControl ActiveControl =>
        _control ?? throw new InvalidOperationException("Phiên chưa bắt đầu chạy.");

    /// <summary>Phiên đang chạy một chức năng.</summary>
    public bool IsBusy => _control is not null;

    /// <summary>Chức năng của lần chạy gần nhất (null khi phiên chưa chạy gì).</summary>
    public AppFunction? CurrentFunction => _currentFunction;

    /// <summary>Tạm dừng / Tiếp tục / Kết thúc chỉ có nghĩa với In công nợ.</summary>
    public bool IsPrintFunction => _currentFunction == AppFunction.PrintDebtInvoice;

    public bool IsPaused => _control?.IsPaused == true;

    /// <summary>Đóng phiên khi phiên đang rảnh — không đóng ngang lúc đang chạy.</summary>
    public bool CanDismiss => !IsBusy;

    private string _title = "Chưa chạy chức năng nào.";
    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private string _logText = string.Empty;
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

    /// <summary>Dòng log chỉ hiện khi có nội dung (thường là lỗi của phiên này).</summary>
    public bool HasLog => !string.IsNullOrWhiteSpace(LogText);

    private DateTime _startedAt = DateTime.Now;
    public DateTime StartedAt
    {
        get => _startedAt;
        private set
        {
            _startedAt = value;
            Notify();
            Notify(nameof(StartedAtText));
        }
    }

    public string StartedAtText => StartedAt.ToString("HH:mm:ss");

    private RunSessionResult? _result;

    /// <summary>Kết quả đối chiếu gần nhất của riêng phiên này.</summary>
    public RunSessionResult? Result => _result;

    /// <summary>Có kết quả để vẽ khối kết quả trong dòng phiên hay chưa.</summary>
    public bool HasResult => _result is not null;

    /// <summary>
    /// Đóng phiên ngay sau khi chức năng đang chạy kết thúc (dùng cho nút
    /// "Đóng tất cả": phiên đang chạy phải dừng và đóng trình duyệt trước).
    /// </summary>
    public bool CloseWhenFinished { get; set; }

    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand ForceStopCommand { get; }
    public ICommand DismissCommand { get; }

    /// <summary>
    /// Kết quả tóm tắt do chức năng tự đặt (ví dụ "Clear xong 12 khách, 0 lỗi").
    /// Nếu không đặt, phiên dùng trạng thái kết thúc chung ("Hoàn thành.").
    /// </summary>
    public string? CompletedStatus { get; set; }

    /// <summary>
    /// Bắt đầu một chức năng trong phiên này. Tạo RunControl mới cho mỗi lần
    /// chạy (CancellationTokenSource chỉ huỷ được một lần).
    /// </summary>
    public void BeginRun(
        RunControl control,
        AppFunction function,
        string title,
        string initialStatus)
    {
        _control = control;
        _currentFunction = function;
        Title = title;
        StartedAt = DateTime.Now;
        CompletedStatus = null;
        LogText = string.Empty;
        StatusText = initialStatus;
        ClearResult();

        Notify(nameof(Control));
        Notify(nameof(IsBusy));
        Notify(nameof(IsPaused));
        Notify(nameof(CanDismiss));
        Notify(nameof(CurrentFunction));
        Notify(nameof(IsPrintFunction));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Kết thúc lần chạy hiện tại: đặt trạng thái cuối và giải phóng RunControl.</summary>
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

    /// <summary>Service gọi callback này để báo tiến trình của phiên này.</summary>
    public void SetStatus(string status) => StatusText = status;

    /// <summary>Ghi một dòng vào log riêng của phiên này.</summary>
    public void Log(string message) => LogText = message;

    /// <summary>Ghi kết quả vào chính phiên này — không đụng tới phiên khác.</summary>
    public void SetResult(RunSessionResult result)
    {
        _result = result;
        Notify(nameof(Result));
        Notify(nameof(HasResult));
    }

    private void ClearResult()
    {
        if (_result is null) return;
        _result = null;
        Notify(nameof(Result));
        Notify(nameof(HasResult));
    }

    /// <summary>Nút "Dừng tất cả phiên" của cửa sổ chính dừng riêng phiên này.</summary>
    public void ForceStopFromOutside()
    {
        if (!IsBusy) return;
        ExecuteForceStop();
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

    private void ExecuteStop()
    {
        _control?.Stop();
        StatusText = "Đang dừng...";
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Dừng ngay: huỷ token + đóng trình duyệt của riêng phiên này.</summary>
    private void ExecuteForceStop()
    {
        if (_control is null) return;

        StatusText = "Đang dừng ngay...";
        _control.ForceStop();
        CommandManager.InvalidateRequerySuggested();
    }

    private void ExecuteDismiss() => DismissRequested?.Invoke(this, EventArgs.Empty);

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
/// Kết quả của một phiên. Chỉ chứa dữ liệu, không chứa màu sắc/định dạng UI —
/// XAML dùng DataTrigger trên <see cref="IsMatched"/> để chọn màu chữ.
///
/// Ledger/Qr để null khi phiên chỉ lấy một nguồn (Lấy Sổ cái / Lấy QR) — nhờ vậy
/// mỗi phiên chỉ hiện đúng phần dữ liệu nó thật sự thu được, không bị ghép nhầm
/// với kết quả của phiên khác.
/// </summary>
public sealed record RunSessionResult(
    decimal? Ledger,
    decimal? Qr,
    DateTime From,
    DateTime To)
{
    public bool HasLedger => Ledger.HasValue;

    public bool HasQr => Qr.HasValue;

    /// <summary>Chỉ phiên Đối chiếu mới có đủ hai nguồn để tính chênh lệch.</summary>
    public bool HasDifference => Ledger.HasValue && Qr.HasValue;

    public decimal Difference => (Qr ?? 0m) - (Ledger ?? 0m);

    public bool IsMatched => Difference == 0m;

    public string RangeText => $"Thời gian : {From:dd/MM/yyyy HH:mm} → {To:dd/MM/yyyy HH:mm}";

    public string LedgerText => $"{Ledger ?? 0m:N0} VND";

    public string QrText => $"{Qr ?? 0m:N0} VND";

    public string DifferenceText => $"Chênh lệch : {Difference:N0} VND";
}
