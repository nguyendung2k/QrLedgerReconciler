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
    // Chức năng chạy trong phiên đang chọn (CurrentSession). Bấm "Phiên mới" để
    // mở thêm phiên → các lần bấm Bắt đầu sau đó chạy trong phiên mới. Muốn chạy
    // song song thì mở nhiều phiên; làm tuần tự thì dùng lại đúng một dòng thay
    // vì sinh thêm dòng cho mỗi lần chạy.
    public ObservableCollection<RunSession> Sessions { get; } = new();

    private readonly ProfileSlotPool _profilePool = new();

    /// <summary>Số phiên tối đa được mở — chặn mở quá nhiều Chrome cùng lúc.</summary>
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
    /// Có thể bấm Bắt đầu: phiên hiện tại đang rảnh. Khi chưa có phiên nào thì
    /// vẫn cho bấm — RunSessionAsync tự mở phiên đầu tiên.
    /// </summary>
    public bool CanStartRun => CurrentSession is null || !CurrentSession.IsBusy;

    /// <summary>Dòng nhỏ dưới nút Bắt đầu: chức năng sẽ chạy ở phiên nào.</summary>
    public string RunTargetText
    {
        get
        {
            var session = CurrentSession;
            if (session is null) return "Chưa có phiên nào — bấm \"Phiên mới\" để mở.";

            return session.IsBusy
                ? $"{session.Name} đang chạy — bấm \"Phiên mới\" để chạy song song."
                : $"Chức năng sẽ chạy trong {session.Name}.";
        }
    }

    public bool IsRunning => Sessions.Any(s => s.IsBusy);

    public int ActiveSessionCount => Sessions.Count(s => s.IsBusy);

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

        await RunSessionAsync(AppFunction.GetLedger, "Đang lấy dữ liệu sổ cái...", async session =>
        {
            var ledger = await _service.GetLedgerOnlyAsync(
                req, session.SetStatus, session.ActiveControl,
                _settings.IsHeadless(AppFunction.GetLedger));

            // Chỉ phiên này có số sổ cái — không ghép với QR của phiên khác.
            var result = new RunSessionResult(ledger, null, req.From, req.To);
            SetSessionResult(session, result);
            session.CompletedStatus = "Đã lấy dữ liệu sổ cái.";
        });
    }

    private async void ExecuteGetQr()
    {
        if (!TryGetRequest(out var req)) return;

        await RunSessionAsync(AppFunction.GetQr, "Đang lấy dữ liệu QR Code...", async session =>
        {
            var qr = await _service.GetQrOnlyAsync(
                req, session.SetStatus, session.ActiveControl,
                _settings.IsHeadless(AppFunction.GetQr));

            // Chỉ phiên này có số QR — không ghép với sổ cái của phiên khác.
            var result = new RunSessionResult(null, qr, req.From, req.To);
            SetSessionResult(session, result);
            session.CompletedStatus = "Đã lấy dữ liệu QR Code.";
        });
    }

    private async void ExecuteReconcile()
    {
        if (!TryGetRequest(out var req)) return;

        await RunSessionAsync(AppFunction.Reconcile, "Đang kiểm tra dữ liệu...", async session =>
        {
            var result = await _service.RunAsync(
                req, session.SetStatus, session.ActiveControl,
                _settings.IsHeadless(AppFunction.Reconcile));

            SetSessionResult(session,
                new RunSessionResult(result.LedgerTotal, result.QrTotal, req.From, req.To));
            session.CompletedStatus = result.Difference == 0
                ? "Đã đối chiếu khớp."
                : "Đối chiếu có chênh lệch.";
        });
    }

    private async void ExecuteClearShift()
    {
        if (!TryGetRequest(out var req)) return;

        if (_showConfirm("Xác nhận", $"Thao tác sẽ xử lý từ {req.From:dd/MM/yyyy} đến {req.To:dd/MM/yyyy}.\n\nTiếp tục?") != MessageBoxResult.Yes)
            return;

        await RunSessionAsync(AppFunction.ClearShift, "Đang Clear sổ giao ca...", async session =>
        {
            await _service.ClearShiftAsync(req, session.SetStatus, session.ActiveControl,
                _settings.IsHeadless(AppFunction.ClearShift));

            // Không bật popup khi xong: kết quả hiện ngay ở dòng trạng thái của phiên.
            session.CompletedStatus = "Đã hoàn thành Clear sổ giao ca.";
        });
    }

    private async void ExecutePrintShiftProductReport()
    {
        if (!TryGetRequest(out var req)) return;

        if (_showConfirm("Xác nhận", $"Sẽ in Bảng phân chia sản phẩm cho tất cả ca từ {req.From:dd/MM/yyyy} đến {req.To:dd/MM/yyyy}.\n\nTiếp tục?") != MessageBoxResult.Yes)
            return;

        await RunSessionAsync(AppFunction.PrintShiftProductReport, "Đang in Bảng phân chia sản phẩm...", async session =>
        {
            var service = new ShiftProductReportService();
            await service.RunAsync(req, session.SetStatus, session.ActiveControl,
                _settings.IsHeadless(AppFunction.PrintShiftProductReport));

            session.CompletedStatus = "Đã hoàn thành in Bảng phân chia sản phẩm.";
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
            $"Đang clear công nợ tháng {toDate:MM/yyyy}...", async session =>
        {
            var service = new ClearDebtService();
            var result = await service.RunAsync(request, session.SetStatus, session.ActiveControl,
                _settings.IsHeadless(AppFunction.ClearDebt));

            // Không popup: trạng thái cuối của dòng phiên đã nêu số khách + số lỗi.
            // Chi tiết lỗi (nếu có) ghi vào dòng log của phiên.
            session.CompletedStatus =
                $"Clear xong {result.SuccessCount} khách, {result.Errors.Count} lỗi.";

            if (result.Errors.Count > 0)
                session.Log(string.Join("\n", result.Errors));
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

        await RunSessionAsync(AppFunction.PrintDebtInvoice, "Đang in hoá đơn công nợ...", async session =>
        {
            var service = new InvoicePrintingService();
            await service.PrintDebtInvoicesAsync(
                req,
                customerCode.Trim(),
                session.SetStatus,
                session.ActiveControl,
                documentType,
                _settings.IsHeadless(AppFunction.PrintDebtInvoice));

            session.CompletedStatus = "Đã in xong tất cả hoá đơn công nợ.";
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
    /// Chạy chức năng đang chọn trong PHIÊN HIỆN TẠI (CurrentSession). Không tự
    /// tạo phiên mới mỗi lần bấm Bắt đầu — phiên mới chỉ được mở bằng nút "Phiên
    /// mới". Nhờ vậy bấm nhiều chức năng liên tiếp vẫn gọn trong một dòng; muốn
    /// chạy song song thì mở thêm phiên.
    /// </summary>
    private async Task RunSessionAsync(
        AppFunction function,
        string initialStatus,
        Func<RunSession, Task> operation)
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

        if (session.IsBusy)
        {
            _showMessage($"{session.Name} đang chạy. Bấm \"Phiên mới\" để chạy song song.");
            return;
        }

        // RunControl MỚI cho mỗi lần chạy: CancellationTokenSource chỉ Cancel()
        // được một lần nên không tái sử dụng giữa các chức năng trong cùng phiên.
        var control = new RunControl
        {
            Function = function,
            ProfileDirectory = session.ProfileDirectory
        };

        var title = $"{function.DisplayName()} · {SelectedAccountName}";
        session.BeginRun(control, function, title, initialStatus);
        NotifyRunStateChanged();

        // Trạng thái cuối phải phản ánh đúng kết quả — trước đây lỗi vẫn ghi
        // "Hoàn thành." khiến người dùng tưởng đã xong việc.
        var finalStatus = "Hoàn thành.";

        try
        {
            await operation(session);
        }
        catch (Exception) when (session.ActiveControl.ForceStopRequested)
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
            // Lỗi hiện ngay trong dòng phiên — không bật popup làm gián đoạn.
            session.Log(ex.Message);
            finalStatus = "Có lỗi xảy ra.";
        }
        finally
        {
            // Chức năng có kết quả tóm tắt riêng (vd Clear công nợ) thì hiện nó;
            // còn lại dùng trạng thái kết thúc chung. Finish() cũng Dispose
            // RunControl vì từ đây không còn ai dùng token này.
            session.Finish(session.CompletedStatus ?? finalStatus);

            if (session.CloseWhenFinished)
            {
                // "Đóng tất cả": phiên đang chạy được đánh dấu, dừng xong thì đóng.
                session.CloseWhenFinished = false;
                CloseSessionSilently(session);
            }

            NotifyRunStateChanged();
        }
    }

    /// <summary>Bỏ phiên khỏi danh sách + nhả khe profile; gọi ngay trong finally.</summary>
    private void CloseSessionSilently(RunSession session)
    {
        session.DismissRequested -= OnSessionDismissRequested;
        session.PropertyChanged -= OnSessionPropertyChanged;

        // Ghi nhớ trước khi xoá: ListBox có thể đẩy CurrentSession về null ngay
        // khi item bị bỏ khỏi ItemsSource, nên so sánh sau đó sẽ trượt.
        var wasCurrent = ReferenceEquals(CurrentSession, session);

        Sessions.Remove(session);
        _profilePool.Release(session.ProfileDirectory);

        // Phiên bị đóng là phiên đang chọn (hoặc không còn phiên nào được chọn)
        // → chọn lại phiên cuối cùng còn lại để Bắt đầu có đích rõ ràng.
        if (wasCurrent || CurrentSession is null)
            CurrentSession = Sessions.LastOrDefault();
    }

    /// <summary>Người dùng bấm "X" trên dòng phiên → đóng phiên đó.</summary>
    private void OnSessionDismissRequested(object? sender, EventArgs e)
    {
        if (sender is not RunSession session) return;

        // Nút X chỉ bấm được khi phiên rảnh; phiên đang chạy phải Dừng ngay trước.
        if (session.IsBusy) return;

        CloseSessionSilently(session);
        NotifyRunStateChanged();
    }

    /// <summary>
    /// Mở phiên mới và đặt làm phiên hiện tại — các lần bấm Bắt đầu sau đó chạy
    /// trong phiên này. Cấp khe profile ngay khi tạo để mọi chức năng của phiên
    /// dùng chung cookie đăng nhập EGAS.
    /// </summary>
    private void ExecuteNewSession()
    {
        if (Sessions.Count >= MaxSessions)
        {
            _showMessage($"Đã mở tối đa {MaxSessions} phiên. Hãy đóng bớt phiên cũ.");
            return;
        }

        var session = new RunSession(++_sessionCounter)
        {
            ProfileDirectory = _profilePool.Acquire()
        };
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
        if (e.PropertyName is not (nameof(RunSession.IsBusy) or nameof(RunSession.IsPaused))) return;

        Notify(nameof(CanStartRun));
        Notify(nameof(RunTargetText));
        Notify(nameof(IsRunning));
        Notify(nameof(ActiveSessionCount));
        Notify(nameof(CanStopAll));
        Notify(nameof(ShowStopAll));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// "Đóng tất cả phiên": phiên rảnh đóng ngay; phiên đang chạy được buộc dừng
    /// và tự đóng khi chức năng kết thúc (xem RunSessionAsync.finally).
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

        // Dòng trạng thái chung chỉ tóm tắt số phiên; tiến trình chi tiết nằm ở
        // từng dòng trong danh sách phiên.
        StatusText = ActiveSessionCount > 0
            ? $"Đang chạy {ActiveSessionCount} phiên."
            : HasSessions ? "Không có phiên nào đang chạy." : string.Empty;

        Notify(nameof(IsRunning));
        Notify(nameof(ActiveSessionCount));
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

    private void SetSessionResult(RunSession session, RunSessionResult result)
    {
        // Kết quả chỉ ghi vào chính phiên này; mỗi dòng hiện kết quả của riêng mình.
        session.SetResult(result);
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
