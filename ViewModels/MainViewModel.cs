using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using QrLedgerReconciler.Infrastructure;
using QrLedgerReconciler.Services;
using QrLedgerReconciler.Models;

namespace QrLedgerReconciler.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly ReconciliationService _service = new();
    private readonly Action<string> _showMessage;
    private readonly Func<string, string, MessageBoxResult> _showConfirm;
    private readonly IDialogService _dialogService;
    private readonly AccountStore _accountStore;
    private readonly SettingsStore _settings;
    private readonly Window? _owner;

    public event PropertyChangedEventHandler? PropertyChanged;

    // Input Properties
    private static readonly string DefaultFromDate = DateTime.Today.ToString("dd/MM/yyyy 00:00");
    private static readonly string DefaultToDate = DateTime.Today.AddDays(1).AddMinutes(-1).ToString("dd/MM/yyyy HH:mm");

    public string FromDate { get; set; } = DefaultFromDate;
    public string ToDate { get; set; } = DefaultToDate;
    public string UserName { get; set; } = string.Empty;

    // Không dùng auto-property: PasswordBox bên code-behind ghi trực tiếp vào
    // _password khi người dùng gõ tay, nên chỉ cần getter/setter thường.
    public string Password { get; set; } = string.Empty;

    /// <summary>Tài khoản EGAS đang hoạt động (ẩn các tài khoản đã tắt).</summary>
    public ObservableCollection<UserAccount> Accounts { get; } = new();

    private UserAccount? _selectedAccount;
    public UserAccount? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (ReferenceEquals(_selectedAccount, value)) return;

            _selectedAccount = value;

            if (value is not null)
            {
                UserName = value.UserName;
                Password = value.Password;
                Notify(nameof(UserName));
                Notify(nameof(Password));
            }

            Notify();
            Notify(nameof(SelectedAccountName));
            Notify(nameof(CanPrintDebtInvoice));
            Notify(nameof(CanEditCustomerCode));
            Notify(nameof(CanClearDebt));

            // Danh sách chức năng bên trái chỉ chứa các chức năng được cấp quyền
            // cho tài khoản đang chọn → nạp lại khi đổi tài khoản.
            RefreshFunctionList();

            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string SelectedAccountName => _selectedAccount?.DisplayName ?? "(chưa chọn)";

    /// <summary>Tài khoản hiện tại có được dùng chức năng này không.</summary>
    private bool CanUse(AppFunction function)
        => _selectedAccount?.CanUse(function) ?? false;

    /// <summary>Quyền In công nợ — dùng để khoá ô mã khách hàng &amp; loại chứng từ.</summary>
    public bool CanPrintDebtInvoice => CanUse(AppFunction.PrintDebtInvoice);

    /// <summary>Quyền Clear công nợ tháng — dùng để khoá nút Clear công nợ.</summary>
    public bool CanClearDebt => CanUse(AppFunction.ClearDebt);

    private string _customerCode = string.Empty;
    public string CustomerCode
    {
        get => _customerCode;
        set => SetProperty(ref _customerCode, value);
    }

    private string _statusText = string.Empty;
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => SetProperty(ref _isBusy, value); }



    // ----- Phiên làm việc -----
    // Mỗi phiên là một NHÓM các lần chạy. Trong một phiên có thể chạy nhiều
    // chức năng CÙNG LÚC: mỗi lần bấm Bắt đầu tạo thêm một RunTask riêng (Chrome,
    // trạng thái, log, kết quả riêng). Bấm "Phiên mới" khi muốn tách nhóm khác.
    public ObservableCollection<RunSession> Sessions { get; } = new();

    private readonly ProfileSlotPool _profilePool = new();

    /// <summary>
    /// Số chức năng được chạy đồng thời tối đa trên toàn ứng dụng. Mỗi lần chạy
    /// mở một Chrome riêng nên cần chặn trần để không làm kiệt tài nguyên máy.
    /// </summary>
    private const int MaxConcurrentTasks = 6;

    /// <summary>Số phiên tối đa được mở — mỗi phiên là một nhóm lần chạy.</summary>
    private const int MaxSessions = 6;

    private int _sessionCounter;

    private RunSession? _currentSession;

    /// <summary>Phiên nhận chức năng khi bấm Bắt đầu (dòng đang được chọn).</summary>
    public RunSession? CurrentSession
    {
        get => _currentSession;
        set
        {
            if (ReferenceEquals(_currentSession, value)) return;

            _currentSession = value;
            Notify();
            Notify(nameof(RunTargetText));
            Notify(nameof(CanStartRun));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// Còn chỗ để bấm Bắt đầu. Phiên đang chạy KHÔNG chặn chức năng khác — đó là
    /// điểm chính của nhiều lần chạy song song trong cùng phiên; chỉ chặn khi
    /// tổng số lần chạy đồng thời đã đạt trần.
    /// </summary>
    public bool CanStartRun => ActiveTaskCount < MaxConcurrentTasks;

    /// <summary>Dòng nhỏ dưới nút Bắt đầu: chức năng sẽ chạy ở phiên nào.</summary>
    public string RunTargetText
    {
        get
        {
            var session = CurrentSession;
            if (session is null)
                return Sessions.Count == 0
                    ? "Chưa có phiên nào — bấm \"Phiên mới\" để mở."
                    : "Chọn một phiên trong danh sách để chạy chức năng.";

            return $"Chức năng sẽ chạy trong {session.Name}" +
                   (session.IsBusy
                       ? $" (đang chạy {session.ActiveTaskCount} chức năng khác)."
                       : ".");
        }
    }

    public bool IsRunning => Sessions.Any(s => s.IsBusy);

    public int ActiveSessionCount => Sessions.Count(s => s.IsBusy);

    /// <summary>Tổng số chức năng đang chạy trên mọi phiên — dùng chặn trần.</summary>
    public int ActiveTaskCount => Sessions.Sum(s => s.ActiveTaskCount);

    public bool HasSessions => Sessions.Count > 0;

    /// <summary>
    /// Form nhập luôn sửa được: mỗi phiên đã chụp lại giá trị form tại thời điểm
    /// bấm Bắt đầu, nên sửa form sau đó không ảnh hưởng phiên đang chạy.
    /// </summary>
    public bool CanEditInputs => true;

    /// <summary>Ô mã khách hàng + loại chứng từ: chỉ cần quyền In công nợ.</summary>
    public bool CanEditCustomerCode => CanPrintDebtInvoice;

    /// <summary>Nút "Dừng tất cả phiên" chỉ bật khi có ít nhất một phiên đang chạy.</summary>
    public bool CanStopAll => IsRunning;

    /// <summary>Chỉ hiện nút dừng khi có phiên đang chạy.</summary>
    public bool ShowStopAll => IsRunning;

    // ----- Chọn chức năng (menu bên trái) -----
    // Ứng dụng chỉ hiển thị ô nhập + nút chạy của chức năng đang chọn.
    public ObservableCollection<FunctionItem> Functions { get; } = new();

    private FunctionItem? _selectedFunction;
    public FunctionItem? SelectedFunction
    {
        get => _selectedFunction;
        set
        {
            if (ReferenceEquals(_selectedFunction, value)) return;

            _selectedFunction = value;

            NotifySelectionChanged();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void NotifySelectionChanged()
    {
        Notify(nameof(SelectedFunction));
        Notify(nameof(SelectedFunctionName));
        Notify(nameof(HasSelectedFunction));
        Notify(nameof(HasNoSelectedFunction));
        Notify(nameof(HasNoFunctionGrants));
        Notify(nameof(ShowsDateRange));
        Notify(nameof(ShowCustomerFields));
    }

    public string SelectedFunctionName => _selectedFunction?.DisplayName ?? string.Empty;

    public bool HasSelectedFunction => _selectedFunction is not null;

    /// <summary>Chưa chọn chức năng nào trong menu trái.</summary>
    public bool HasNoSelectedFunction => _selectedFunction is null;

    /// <summary>Tài khoản đang chọn thật sự không được cấp quyền chức năng nào
    /// (khác với "chưa chọn" — tài khoản có quyền nhưng người dùng chưa bấm chọn).</summary>
    public bool HasNoFunctionGrants => _selectedAccount is not null && Functions.Count == 0;

    private AppFunction? SelectedAppFunction => _selectedFunction?.Function;

    // Chức năng đang chọn có cần ô Từ ngày / Đến ngày không.
    // Clear công nợ tự tính tháng trước nên không dùng khoảng ngày.
    public bool ShowsDateRange => HasSelectedFunction && SelectedAppFunction != AppFunction.ClearDebt;

    // Ô mã khách hàng + loại chứng từ chỉ thuộc chức năng In công nợ.
    public bool ShowCustomerFields => SelectedAppFunction == AppFunction.PrintDebtInvoice;

    // Nút chạy chính ở khung bên phải.
    public ICommand RunSelectedFunctionCommand { get; }

    /// <summary>
    /// Nạp lại menu chức năng theo quyền của tài khoản đang chọn.
    /// Giữ nguyên chức năng đang chọn nếu tài khoản mới vẫn có quyền đó,
    /// ngược lại bỏ chọn để người dùng tự chọn (không tự chọn mặc định).
    /// </summary>
    private void RefreshFunctionList()
    {
        var previous = _selectedFunction?.Function;

        Functions.Clear();
        foreach (var function in AppFunctionExtensions.AllFunctions)
        {
            if (CanUse(function))
                Functions.Add(new FunctionItem(function));
        }

        // Nếu chức năng trước đó vẫn được cấp quyền thì giữ nguyên, còn không thì
        // không chọn mặc định (gán null) để màn hình chính hiện "chưa chọn chức năng".
        var keep = Functions.FirstOrDefault(f => f.Function == previous);
        SetSelectedFunctionSilently(keep);
    }

    private void SetSelectedFunctionSilently(FunctionItem? item)
    {
        // Gán field trực tiếp thay vì qua setter: list vừa được dựng lại, setter
        // sẽ so sánh reference và có thể bỏ qua item mới cùng chức năng.
        _selectedFunction = item;

        NotifySelectionChanged();
        CommandManager.InvalidateRequerySuggested();
    }

    // Commands
    public ICommand PickFromDateCommand { get; }
    public ICommand PickToDateCommand { get; }
    public ICommand StopAllCommand { get; }
    public ICommand NewSessionCommand { get; }
    public ICommand CloseAllSessionsCommand { get; }

    private const string DateFormat = "dd/MM/yyyy HH:mm";

    public MainViewModel(Action<string> showMessage,
                         Func<string, string, MessageBoxResult> showConfirm,
                         IDialogService dialogService,
                         AccountStore accountStore,
                         SettingsStore settings,
                         Window? owner = null)
    {
        _showMessage = showMessage;
        _showConfirm = showConfirm;
        _dialogService = dialogService;
        _accountStore = accountStore;
        _settings = settings;
        _owner = owner;

        PickFromDateCommand = new RelayCommand(ExecutePickFromDate);
        PickToDateCommand = new RelayCommand(ExecutePickToDate);

        // Mọi phiên đều có thể bị buộc dừng; tạm dừng/tiếp tục/kết thúc nằm trên
        // từng dòng phiên (RunSession), không phải command cấp màn hình.
        StopAllCommand = new RelayCommand(ExecuteStopAll, () => CanStopAll);
        NewSessionCommand = new RelayCommand(ExecuteNewSession, () => Sessions.Count < MaxSessions);
        CloseAllSessionsCommand = new RelayCommand(ExecuteCloseAllSessions, () => HasSessions);

        RunSelectedFunctionCommand = new RelayCommand(
            ExecuteSelectedFunction,
            () => HasSelectedFunction
                  && CanStartRun
                  && _selectedAccount?.CanUse(SelectedAppFunction!.Value) == true);

        OpenAccountManagerCommand = new RelayCommand(ExecuteOpenAccountManager);

        ReloadAccounts();

        /*  Mặc định chọn tài khoản "2112220" nếu có; nếu không thì lấy tài khoản đầu
            tiên đang hoạt động. Không chọn chức năng nào để người dùng tự chọn.  */
        _selectedAccount = null;
        SelectedAccount = FindDefaultAccount();

        // Không có tài khoản nào thì dựng menu rỗng; có tài khoản thì menu được
        // nạp ở setter trên và được giữ không chọn chức năng nào.
        RefreshFunctionList();

        Notify(nameof(SelectedAccount));

        // Mở sẵn một phiên để người dùng bấm Bắt đầu được ngay.
        ExecuteNewSession();
    }

    /// <summary>
    /// Tài khoản mặc định khi mở app: ưu tiên "2112220", sau đó tới tài khoản đầu
    /// tiên đang hoạt động; không có tài khoản nào thì trả về null.
    /// </summary>
    private UserAccount? FindDefaultAccount()
        => Accounts.FirstOrDefault(a =>
               string.Equals(a.UserName, DefaultAccountUserName, StringComparison.OrdinalIgnoreCase))
           ?? (Accounts.Count > 0 ? Accounts[0] : null);

    private const string DefaultAccountUserName = "2112220";

    private void ReloadAccounts()
    {
        Accounts.Clear();

        foreach (var account in _accountStore.Accounts.Where(a => a.IsEnabled))
            Accounts.Add(account);
    }

    public ICommand OpenAccountManagerCommand { get; }

    private void ExecuteOpenAccountManager()
    {
        if (!_dialogService.ShowAdminLogin(_accountStore))
            return;

        _dialogService.ShowAccountManager(
            _accountStore,
            _settings,
            _owner ?? Application.Current.MainWindow,
            _showMessage,
            _showConfirm);

        // Sau khi đóng màn hình quản lý, nạp lại danh sách + chọn lại.
        // Ép chọn lại từ đầu vì tài khoản đang chọn có thể vừa bị sửa (mật khẩu,
        // quyền) — nếu giữ nguyên reference thì setter bỏ qua và nút không cập nhật.
        _selectedAccount = null;
        ReloadAccounts();
        SelectedAccount = FindDefaultAccount();

        // Quyền có thể vừa thay đổi → dựng lại menu chức năng.
        RefreshFunctionList();
    }

    /// <summary>
    /// Nút chạy duy nhất ở khung chi tiết: chạy chức năng đang chọn trong menu trái.
    /// </summary>
    private void ExecuteSelectedFunction()
    {
        switch (SelectedAppFunction)
        {
            case AppFunction.GetLedger:
                ExecuteGetLedger();
                break;
            case AppFunction.GetQr:
                ExecuteGetQr();
                break;
            case AppFunction.Reconcile:
                ExecuteReconcile();
                break;
            case AppFunction.ClearShift:
                ExecuteClearShift();
                break;
            case AppFunction.PrintDebtInvoice:
                ExecutePrintDebtInvoices(CustomerCode);
                break;
            case AppFunction.PrintShiftProductReport:
                ExecutePrintShiftProductReport();
                break;
            case AppFunction.ClearDebt:
                ExecuteClearDebt();
                break;
        }
    }

    private async void ExecuteGetLedger()
    {
        if (!TryGetRequest(out var req)) return;

        await RunSessionAsync(AppFunction.GetLedger, "Đang lấy dữ liệu sổ cái...", async task =>
        {
            var ledger = await _service.GetLedgerOnlyAsync(
                req, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.GetLedger));

            // Chỉ tác vụ này có số sổ cái — không ghép với QR của tác vụ khác.
            task.SetResult(new RunSessionResult(ledger, null, req.From, req.To));
            task.CompletedStatus = "Đã lấy dữ liệu sổ cái.";
        });
    }

    private async void ExecuteGetQr()
    {
        if (!TryGetRequest(out var req)) return;

        await RunSessionAsync(AppFunction.GetQr, "Đang lấy dữ liệu QR Code...", async task =>
        {
            var qr = await _service.GetQrOnlyAsync(
                req, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.GetQr));

            // Chỉ tác vụ này có số QR — không ghép với sổ cái của tác vụ khác.
            task.SetResult(new RunSessionResult(null, qr, req.From, req.To));
            task.CompletedStatus = "Đã lấy dữ liệu QR Code.";
        });
    }

    private async void ExecuteReconcile()
    {
        if (!TryGetRequest(out var req)) return;

        await RunSessionAsync(AppFunction.Reconcile, "Đang kiểm tra dữ liệu...", async task =>
        {
            var result = await _service.RunAsync(
                req, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.Reconcile));

            task.SetResult(new RunSessionResult(result.LedgerTotal, result.QrTotal, req.From, req.To));
            task.CompletedStatus = result.Difference == 0
                ? "Đã đối chiếu khớp."
                : "Đối chiếu có chênh lệch.";
        });
    }

    private async void ExecuteClearShift()
    {
        if (!TryGetRequest(out var req)) return;

        if (_showConfirm("Xác nhận", $"Thao tác sẽ xử lý từ {req.From:dd/MM/yyyy} đến {req.To:dd/MM/yyyy}.\n\nTiếp tục?") != MessageBoxResult.Yes)
            return;

        await RunSessionAsync(AppFunction.ClearShift, "Đang Clear sổ giao ca...", async task =>
        {
            await _service.ClearShiftAsync(req, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.ClearShift));

            // Không bật popup khi xong: kết quả hiện ngay ở dòng trạng thái của tác vụ.
            task.CompletedStatus = "Đã hoàn thành Clear sổ giao ca.";
        });
    }

    private async void ExecutePrintShiftProductReport()
    {
        if (!TryGetRequest(out var req)) return;

        if (_showConfirm("Xác nhận", $"Sẽ in Bảng phân chia sản phẩm cho tất cả ca từ {req.From:dd/MM/yyyy} đến {req.To:dd/MM/yyyy}.\n\nTiếp tục?") != MessageBoxResult.Yes)
            return;

        await RunSessionAsync(AppFunction.PrintShiftProductReport, "Đang in Bảng phân chia sản phẩm...", async task =>
        {
            var service = new ShiftProductReportService();
            await service.RunAsync(req, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.PrintShiftProductReport));

            task.CompletedStatus = "Đã hoàn thành in Bảng phân chia sản phẩm.";
        });
    }

    /// <summary>
    /// Clear công nợ tháng trước: lấy mốc cuối tháng trước (23:58 ngày cuối)
    /// rồi chạy ClearDebtService từ đầu ngày hôm sau? — Không: khoảng tính theo
    /// tháng trước, từ 00:00 ngày 1 đến 23:58 ngày cuối tháng.
    /// </summary>
    private async void ExecuteClearDebt()
    {
        if (string.IsNullOrWhiteSpace(UserName))
        {
            _showMessage("Nhập tài khoản EGAS.");
            return;
        }

        if (string.IsNullOrWhiteSpace(Password))
        {
            _showMessage("Nhập mật khẩu EGAS.");
            return;
        }

        var toDate = GetLastDayOfPreviousMonth();

        if (_showConfirm("Xác nhận",
                $"Thao tác sẽ clear công nợ tháng {toDate:MM/yyyy} (đến {toDate:dd/MM/yyyy HH:mm}).\n\nTiếp tục?")
            != MessageBoxResult.Yes)
            return;

        var request = new ReconciliationRequest(
            UserName.Trim(), Password, toDate.AddDays(-1).Date, toDate);

        await RunSessionAsync(AppFunction.ClearDebt,
            $"Đang clear công nợ tháng {toDate:MM/yyyy}...", async task =>
        {
            var service = new ClearDebtService();
            var result = await service.RunAsync(request, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.ClearDebt));

            // Không popup: trạng thái cuối của dòng tác vụ đã nêu số khách + số lỗi.
            // Chi tiết lỗi (nếu có) ghi vào dòng log của tác vụ.
            task.CompletedStatus =
                $"Clear xong {result.SuccessCount} khách, {result.Errors.Count} lỗi.";

            if (result.Errors.Count > 0)
                task.Log(string.Join("\n", result.Errors));
        });
    }

    /// <summary>23:58 ngày cuối cùng của tháng trước.</summary>
    private static DateTime GetLastDayOfPreviousMonth()
    {
        var today = DateTime.Today;
        var lastMonth = today.AddMonths(-1);

        return new DateTime(
            lastMonth.Year,
            lastMonth.Month,
            DateTime.DaysInMonth(lastMonth.Year, lastMonth.Month),
            23, 58, 0);
    }

    public string? DocumentType { get; set; } = "Tất cả";

    /// <summary>Loại chứng từ chọn được ở ô "Loại chứng từ" cạnh mã khách hàng.</summary>
    public List<string> DocumentTypeOptions { get; } =
        InvoicePrintingService.DocumentTypes.ToList();

    private async void ExecutePrintDebtInvoices(string? customerCode)
    {
        if (string.IsNullOrWhiteSpace(customerCode))
        {
            _showMessage("Vui lòng nhập mã khách hàng để in hoá đơn.");
            return;
        }

        if (!TryGetRequest(out var req)) return;

        // Chụp lại loại chứng từ tại thời điểm bấm Bắt đầu — phiên chạy song song
        // không bị ảnh hưởng nếu người dùng đổi lựa chọn trên form sau đó.
        var documentType = DocumentType;

        await RunSessionAsync(AppFunction.PrintDebtInvoice, "Đang in hoá đơn công nợ...", async task =>
        {
            var service = new InvoicePrintingService();
            await service.PrintDebtInvoicesAsync(
                req,
                customerCode.Trim(),
                task.SetStatus,
                task.ActiveControl,
                documentType,
                _settings.IsHeadless(AppFunction.PrintDebtInvoice));

            task.CompletedStatus = "Đã in xong tất cả hoá đơn công nợ.";
        });
    }

    /// <summary>
    /// Dừng tất cả phiên: buộc dừng ngay mọi phiên đang chạy bằng cách huỷ token
    /// + đóng trình duyệt của từng phiên. Phiên đã kết thúc thì bỏ qua.
    /// </summary>
    private void ExecuteStopAll()
    {
        var active = Sessions.Where(s => s.IsBusy).ToList();
        if (active.Count == 0) return;

        foreach (var session in active)
            session.ForceStopFromOutside();

        NotifyRunStateChanged();
    }

    /// <summary>
    /// Chạy một chức năng trong PHIÊN HIỆN TẠI (CurrentSession). Mỗi lần bấm Bắt
    /// đầu thêm một RunTask vào phiên — nhiều chức năng có thể chạy ĐỒNG THỜI
    /// trong cùng một phiên, mỗi cái có Chrome/trạng thái/log/kết quả riêng.
    /// Phiên mới chỉ được mở bằng nút "Phiên mới".
    /// </summary>
    private async Task RunSessionAsync(
        AppFunction function,
        string initialStatus,
        Func<RunTask, Task> operation)
    {
        var session = CurrentSession;
        if (session is null)
        {
            // Chưa có phiên nào (hoặc vừa đóng hết) — tự mở phiên đầu tiên để
            // người dùng không phải bấm thêm một bước.
            ExecuteNewSession();
            session = CurrentSession;
            if (session is null) return;
        }

        if (ActiveTaskCount >= MaxConcurrentTasks)
        {
            _showMessage($"Đang chạy tối đa {MaxConcurrentTasks} chức năng cùng lúc. " +
                         "Hãy đợi bớt hoặc dừng một chức năng.");
            return;
        }

        // Mỗi lần chạy một khe profile riêng: có thể chạy cùng chức năng với hai
        // tài khoản khác nhau, và Chrome không cho mở hai persistent context
        // trên cùng một thư mục profile.
        var profileDirectory = _profilePool.Acquire();

        // RunControl MỚI cho mỗi lần chạy: CancellationTokenSource chỉ Cancel()
        // được một lần nên không tái sử dụng giữa các chức năng trong cùng phiên.
        var control = new RunControl
        {
            Function = function,
            ProfileDirectory = profileDirectory
        };

        var title = $"{function.DisplayName()} · {SelectedAccountName}";
        var task = new RunTask(control, function, title, initialStatus)
        {
            ProfileDirectory = profileDirectory
        };

        task.DismissRequested += OnTaskDismissRequested;
        session.AddTask(task);
        NotifyRunStateChanged();

        // Trạng thái cuối phải phản ánh đúng kết quả — trước đây lỗi vẫn ghi
        // "Hoàn thành." khiến người dùng tưởng đã xong việc.
        var finalStatus = "Hoàn thành.";

        try
        {
            await operation(task);
        }
        catch (Exception) when (task.Control?.ForceStopRequested == true)
        {
            // Người dùng đã bấm Dừng. Khi ForceStop đóng trình duyệt, lỗi thật sự
            // ném ra có thể là PlaywrightException đã bị service bọc thành
            // Exception thường — không được hiển thị như lỗi.
            finalStatus = "Đã dừng theo yêu cầu.";
        }
        catch (OperationCanceledException)
        {
            finalStatus = "Đã dừng theo yêu cầu.";
        }
        catch (Exception ex)
        {
            // Lỗi hiện ngay trong dòng tác vụ — không bật popup làm gián đoạn.
            task.Log(ex.Message);
            finalStatus = "Có lỗi xảy ra.";
        }
        finally
        {
            // Chức năng có kết quả tóm tắt riêng (vd Clear công nợ) thì hiện nó;
            // còn lại dùng trạng thái kết thúc chung. Finish() cũng Dispose
            // RunControl vì từ đây không còn ai dùng token này.
            task.Finish(task.CompletedStatus ?? finalStatus);

            // Trả khe profile ngay khi tác vụ xong: trình duyệt đã đóng (service
            // đóng context trong finally của nó trước khi trả về), nên khe dùng
            // lại được cho lần chạy kế tiếp thay vì bị giữ tới lúc đóng dòng.
            ReleaseProfile(task);

            if (session.CloseWhenFinished && !session.IsBusy)
            {
                // "Đóng tất cả" đã yêu cầu đóng phiên; tác vụ cuối vừa xong.
                session.CloseWhenFinished = false;
                CloseSessionSilently(session);
            }

            NotifyRunStateChanged();
        }
    }

    /// <summary>
    /// Trả khe profile của tác vụ về pool. Gọi được nhiều lần: sau lần đầu
    /// <see cref="RunTask.ProfileDirectory"/> đã null nên các lần sau là no-op.
    /// </summary>
    private void ReleaseProfile(RunTask task)
    {
        if (task.ProfileDirectory is null) return;

        _profilePool.Release(task.ProfileDirectory);
        task.ProfileDirectory = null;
    }

    /// <summary>
    /// Bỏ một tác vụ đã xong khỏi phiên + nhả khe profile. Phiên không còn tác
    /// vụ nào thì tự đóng luôn.
    /// </summary>
    private void CloseTaskSilently(RunSession session, RunTask task)
    {
        // Kiểm tra trước khi gỡ sự kiện: tác vụ đang chạy không được đóng ngang.
        if (task.IsBusy || !session.Tasks.Contains(task)) return;

        task.DismissRequested -= OnTaskDismissRequested;

        if (!session.RemoveTask(task)) return;

        ReleaseProfile(task);

        if (!session.HasTasks)
            CloseSessionSilently(session);
    }

    /// <summary>Người dùng bấm "X" trên một tác vụ → đóng riêng tác vụ đó.</summary>
    private void OnTaskDismissRequested(object? sender, EventArgs e)
    {
        if (sender is not RunTask task) return;

        var session = Sessions.FirstOrDefault(s => s.Tasks.Contains(task));
        if (session is null) return;

        // Nút X chỉ bấm được khi tác vụ rảnh; tác vụ đang chạy phải Dừng ngay trước.
        CloseTaskSilently(session, task);
        NotifyRunStateChanged();
    }

    /// <summary>Bỏ phiên khỏi danh sách + nhả khe profile của mọi tác vụ còn lại.</summary>
    private void CloseSessionSilently(RunSession session)
    {
        session.DismissRequested -= OnSessionDismissRequested;
        session.PropertyChanged -= OnSessionPropertyChanged;

        // Ghi nhớ trước khi xoá: ListBox có thể đẩy CurrentSession về null ngay
        // khi item bị bỏ khỏi ItemsSource, nên so sánh sau đó sẽ trượt.
        var wasCurrent = ReferenceEquals(CurrentSession, session);

        Sessions.Remove(session);

        foreach (var task in session.Tasks.ToList())
        {
            task.DismissRequested -= OnTaskDismissRequested;
            if (!session.RemoveTask(task)) continue;

            ReleaseProfile(task);
        }

        // Phiên bị đóng là phiên đang chọn (hoặc không còn phiên nào được chọn)
        // → chọn lại phiên cuối cùng còn lại để Bắt đầu có đích rõ ràng.
        if (wasCurrent || CurrentSession is null)
            CurrentSession = Sessions.LastOrDefault();
    }

    /// <summary>Người dùng bấm "X" trên dòng phiên → đóng cả phiên đó.</summary>
    private void OnSessionDismissRequested(object? sender, EventArgs e)
    {
        if (sender is not RunSession session) return;

        // Nút X chỉ bấm được khi mọi tác vụ trong phiên đã dừng.
        if (session.IsBusy) return;

        CloseSessionSilently(session);
        NotifyRunStateChanged();
    }

    /// <summary>
    /// Mở phiên mới và đặt làm phiên hiện tại — các lần bấm Bắt đầu sau đó thêm
    /// tác vụ vào phiên này.
    /// </summary>
    private void ExecuteNewSession()
    {
        if (Sessions.Count >= MaxSessions)
        {
            _showMessage($"Đã mở tối đa {MaxSessions} phiên. Hãy đóng bớt phiên cũ.");
            return;
        }

        var session = new RunSession(++_sessionCounter);
        session.DismissRequested += OnSessionDismissRequested;
        session.PropertyChanged += OnSessionPropertyChanged;

        Sessions.Add(session);
        CurrentSession = session;
        NotifyRunStateChanged();
    }

    /// <summary>
    /// Phiên đổi trạng thái bận/rảnh → cập nhật lại nhắc "chạy trong phiên nào",
    /// số phiên đang chạy và trạng thái bật/tắt của nút Bắt đầu.
    /// </summary>
    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(RunSession.IsBusy) or nameof(RunSession.ActiveTaskCount))) return;

        Notify(nameof(CanStartRun));
        Notify(nameof(RunTargetText));
        Notify(nameof(IsRunning));
        Notify(nameof(ActiveSessionCount));
        Notify(nameof(ActiveTaskCount));
        Notify(nameof(HasSessions));
        Notify(nameof(CanStopAll));
        Notify(nameof(ShowStopAll));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// "Đóng tất cả phiên": phiên rảnh đóng ngay; phiên đang chạy được đánh dấu,
    /// buộc dừng mọi tác vụ và tự đóng khi tác vụ cuối kết thúc (xem RunSessionAsync.finally).
    /// </summary>
    private void ExecuteCloseAllSessions()
    {
        if (Sessions.Count == 0) return;

        foreach (var session in Sessions.Where(s => s.IsBusy).ToList())
        {
            session.CloseWhenFinished = true;
            session.ForceStopFromOutside();
        }

        foreach (var session in Sessions.Where(s => !s.IsBusy).ToList())
            CloseSessionSilently(session);

        NotifyRunStateChanged();
    }

    /// <summary>
    /// Phát PropertyChanged cho các property suy ra từ trạng thái chạy.
    ///
    /// IsRunning/ActiveSessionCount/... được tính từ Sessions nên không đi qua
    /// SetProperty; vì vậy phải tự thông báo và tự ép WPF gọi lại CanExecute
    /// của mọi command.
    /// </summary>
    private void NotifyRunStateChanged()
    {
        IsBusy = IsRunning;

        // Dòng trạng thái chung chỉ tóm tắt; tiến trình chi tiết nằm ở từng
        // dòng tác vụ trong danh sách phiên.
        StatusText = ActiveTaskCount > 0
            ? $"Đang chạy {ActiveTaskCount} chức năng ở {ActiveSessionCount} phiên."
            : HasSessions ? "Không có chức năng nào đang chạy." : string.Empty;

        Notify(nameof(IsRunning));
        Notify(nameof(ActiveSessionCount));
        Notify(nameof(ActiveTaskCount));
        Notify(nameof(HasSessions));
        Notify(nameof(CanEditInputs));
        Notify(nameof(CanEditCustomerCode));
        Notify(nameof(CanStopAll));
        Notify(nameof(ShowStopAll));
        Notify(nameof(CanStartRun));
        Notify(nameof(RunTargetText));
        CommandManager.InvalidateRequerySuggested();
    }
    private bool TryGetRequest(out ReconciliationRequest request)
    {
        request = null!;

        if (!TryParseDate(FromDate, out var from)) return Fail("Ngày bắt đầu không đúng định dạng.");
        if (!TryParseDate(ToDate, out var to)) return Fail("Ngày kết thúc không đúng định dạng.");
        if (from >= to) return Fail("Ngày bắt đầu phải nhỏ hơn ngày kết thúc.");
        if (string.IsNullOrWhiteSpace(UserName)) return Fail("Nhập tài khoản EGAS.");
        if (string.IsNullOrWhiteSpace(Password)) return Fail("Nhập mật khẩu EGAS.");

        request = new ReconciliationRequest(UserName.Trim(), Password, from, to);
        return true;
    }

    private bool TryParseDate(string text, out DateTime date)
        => DateTime.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private bool Fail(string message)
    {
        _showMessage(message);
        return false;
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        // Các RelayCommand ở đây dựa vào CommandManager.RequerySuggested để
        // biết khi nào cần gọi lại CanExecute. Khi trạng thái chạy đổi từ
        // code-behind (không phải do thao tác chuột trên UI), WPF có thể không
        // tự requery kịp thời — ép nó cập nhật ngay để nút bấm enable/disable
        // đúng lúc.
        CommandManager.InvalidateRequerySuggested();
    }

    private void Notify([CallerMemberName] string propertyName = "")
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    // Date Picker
    private void ExecutePickFromDate()
    {
        var current = TryParseDate(FromDate, out var dt) ? dt : DateTime.Now;
        var selected = _dialogService.ShowDatePicker(current);
        if (selected.HasValue)
            FromDate = selected.Value.ToString(DateFormat);
    }

    private void ExecutePickToDate()
    {
        var current = TryParseDate(ToDate, out var dt) ? dt : DateTime.Now;
        var selected = _dialogService.ShowDatePicker(current);
        if (selected.HasValue)
            ToDate = selected.Value.ToString(DateFormat);
    }
}
