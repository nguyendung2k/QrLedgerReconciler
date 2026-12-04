using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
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

    private string _fromDate = DefaultFromDate;
    private string _toDate = DefaultToDate;

    /// <summary>
    /// Ô "Từ ngày". Người dùng gõ tay thì chỉ nhận số và các ký tự phân tách
    /// (/ : khoảng trắng) — ký tự chữ bị lọc bỏ ngay khi nhập, và mỗi phần
    /// ngày/tháng/giờ/phút chỉ nhận tối đa 2 chữ số (năm 4) nên không gõ quá
    /// được. KHÔNG tự chuẩn hoá khi đang gõ: chuỗi được giữ đúng như người dùng
    /// nhập, chỉ căn lại định dạng "dd/MM/yyyy HH:mm" khi rời ô hoặc lúc bấm
    /// Bắt đầu (xem <see cref="NormalizeDates"/>).
    /// </summary>
    public string FromDate
    {
        get => _fromDate;
        set => SetDateField(ref _fromDate, value, nameof(FromDate));
    }

    /// <summary>Ô "Đến ngày" — cùng cơ chế nhập/chuẩn hoá như "Từ ngày".</summary>
    public string ToDate
    {
        get => _toDate;
        set => SetDateField(ref _toDate, value, nameof(ToDate));
    }

    /// <summary>
    /// Dùng chung cho hai ô ngày giờ: chỉ lọc ký tự lạ và chặn độ dài từng phần.
    /// Cố tình không parse/format lại ở đây — nếu tự thêm số 0 khi vừa gõ "1"
    /// ("1" → "01") thì người dùng không gõ tiếp được số thứ hai ("2") nữa.
    /// </summary>
    private void SetDateField(ref string field, string? input, string propertyName)
    {
        var original = input ?? string.Empty;
        var value = SanitizeDateInput(original);

        if (_selectedFunction?.Function == AppFunction.Reconcile)
            ReconcileNotice = string.Empty;

        if (field == value)
        {
            // Ký tự vừa gõ bị lọc (chữ cái, dấu lạ, hoặc chữ số thứ 3 của một
            // phần) nhưng giá trị không đổi → vẫn phải đẩy lại Text cho TextBox,
            // nếu không nó sẽ giữ nguyên ký tự thừa đang hiển thị.
            if (!string.Equals(original, value, StringComparison.Ordinal))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return;
        }

        SetProperty(ref field, value, propertyName);
    }

    /// <summary>
    /// Căn lại hai ô ngày giờ về "dd/MM/yyyy HH:mm" khi người dùng rời ô. Ô nào
    /// còn dở dang/chưa hợp lệ thì để nguyên để người dùng nhập tiếp, không tự
    /// sửa nội dung đang gõ.
    /// </summary>
    public void NormalizeDates()
    {
        NormalizeDateField(ref _fromDate, nameof(FromDate));
        NormalizeDateField(ref _toDate, nameof(ToDate));
    }

    private void NormalizeDateField(ref string field, string propertyName)
    {
        if (!TryParseFlexibleDate(field, out var parsed)) return;

        var value = parsed.ToString(DateFormat);
        if (field == value) return;

        SetProperty(ref field, value, propertyName);
    }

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
    // Ứng dụng luôn có đúng MỘT phiên, mở sẵn khi khởi động và không xoá được:
    // phiên chỉ là khung hiển thị các lần chạy. Trong phiên chạy được nhiều
    // chức năng CÙNG LÚC: mỗi lần bấm Bắt đầu tạo thêm một RunTask riêng
    // (Chrome, trạng thái, log, kết quả riêng).
    public ObservableCollection<RunSession> Sessions { get; } = new();

    private readonly ProfileSlotPool _profilePool = new();

    /// <summary>
    /// Các chức năng đang trong giai đoạn khởi động (chờ khe profile + tạo Chrome)
    /// nhưng chưa có RunTask. Chặn bấm lặp: người dùng bấm nhanh liên tục cùng
    /// một chức năng sẽ không mở thêm lần chạy nào cho tới khi lần trước vào
    /// danh sách phiên.
    /// </summary>
    private readonly HashSet<AppFunction> _startingFunctions = new();
    private readonly HashSet<(DateTime From, DateTime To)> _reconciliationStartingRanges = new();

    private string _reconcileNotice = string.Empty;
    public string ReconcileNotice
    {
        get => _reconcileNotice;
        private set => SetProperty(ref _reconcileNotice, value);
    }

    /// <summary>
    /// Số chức năng được chạy đồng thời tối đa trên toàn ứng dụng. Mỗi lần chạy
    /// mở một Chrome riêng nên cần chặn trần để không làm kiệt tài nguyên máy.
    /// </summary>
    private const int MaxConcurrentTasks = 6;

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
    /// tổng số lần chạy đồng thời đã đạt trần. Lần chạy đang khởi động cũng được
    /// tính vào tổng để nhiều cú bấm dồn dập không vượt trần.
    /// </summary>
    public bool CanStartRun => ActiveTaskCount + _startingFunctions.Count < MaxConcurrentTasks;

    /// <summary>Dòng nhỏ dưới nút Bắt đầu: chức năng sẽ chạy ở phiên nào.</summary>
    public string RunTargetText
    {
        get
        {
            var session = CurrentSession;
            if (session is null)
                return "Chưa có phiên chạy — khởi động lại ứng dụng để mở phiên.";

            if (SelectedAppFunction is { } selected && !_settings.HasBaseUrl(selected))
                return $"Chưa cấu hình URL EGAS cho chức năng này — vào Quản lý tài khoản → Cài đặt.";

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

    /// <summary>
    /// Nút "Đóng mục đã chọn" chỉ bật khi có ít nhất một CHỨC NĂNG đang được
    /// tích (tích tác vụ đang chạy thì đóng = dừng rồi xoá). Không tích gì thì
    /// không đóng được gì — đã kết thúc vẫn nằm lại để xem kết quả.
    /// </summary>
    public bool CanCloseSelectedTasks
        => Sessions.Any(s => s.SelectedTaskCount > 0);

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
        if (SelectedAppFunction != AppFunction.Reconcile)
            ReconcileNotice = string.Empty;

        Notify(nameof(SelectedFunction));
        Notify(nameof(SelectedFunctionName));
        Notify(nameof(HasSelectedFunction));
        Notify(nameof(HasNoSelectedFunction));
        Notify(nameof(HasNoFunctionGrants));
        Notify(nameof(ShowsDateRange));
        Notify(nameof(ShowCustomerFields));
        Notify(nameof(RunTargetText));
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
    public ICommand StepFromDateCommand { get; }
    public ICommand StepToDateCommand { get; }
    public ICommand CloseSelectedTasksCommand { get; }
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
        StepFromDateCommand = new RelayCommand<string>(StepFromDate, _ => CanEditInputs);
        StepToDateCommand = new RelayCommand<string>(StepToDate, _ => CanEditInputs);

        // Không còn nút "Dừng": muốn dừng thì tích mục rồi đóng (đóng chức năng
        // đang chạy = dừng ngay rồi xoá). Ứng dụng chỉ có MỘT phiên: nút đóng
        // duy nhất nằm ở RunSession.CloseSelectedCommand, nút cấp ứng dụng chỉ
        // đóng đúng các mục đang tích.
        CloseSelectedTasksCommand = new RelayCommand(ExecuteCloseSelectedTasks, () => CanCloseSelectedTasks);

        RunSelectedFunctionCommand = new RelayCommand(
            ExecuteSelectedFunction,
            () => HasSelectedFunction
                  && CanStartRun
                  && !_startingFunctions.Contains(SelectedAppFunction!.Value)
                  && _settings.HasBaseUrl(SelectedAppFunction!.Value)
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

        // Mở sẵn phiên duy nhất để người dùng bấm Bắt đầu được ngay.
        EnsureSingleSession();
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

        // URL EGAS có thể vừa được nhập/sửa → cập nhật trạng thái nút Bắt đầu
        // và dòng gợi ý dưới nút ngay, không cần chọn lại chức năng.
        Notify(nameof(RunTargetText));
        Notify(nameof(CanStartRun));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// Nút chạy duy nhất ở khung chi tiết: chạy chức năng đang chọn trong menu trái.
    /// </summary>
    private void ExecuteSelectedFunction()
    {
        // WPF chỉ gọi CanExecute khi trạng thái focus/chuột thay đổi; nhiều cú
        // click trong cùng một nhịp có thể lọt qua trước khi nút kịp tắt. Chặn
        // lại ở đây để mỗi chức năng chỉ có một lần khởi động tại một thời điểm.
        var function = SelectedAppFunction;
        if (function is not { } selected) return;
        if (_startingFunctions.Contains(selected)) return;

        // Mỗi chức năng chạy trên URL EGAS riêng, nhập ở Quản lý tài khoản →
        // Cài đặt. Không có config thì không đoán URL nào cả — không mở Chrome.
        if (!_settings.HasBaseUrl(selected))
        {
            _showMessage(
                $"Chức năng \"{selected.DisplayName()}\" chưa được cấu hình URL EGAS.\n\n" +
                "Vào Quản lý tài khoản → Cài đặt để nhập địa chỉ máy chủ EGAS cho chức năng này.");
            return;
        }

        switch (selected)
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

        // Đọc URL một lần tại thời điểm bắt đầu — giống cách chụp lại form.
        var baseUrl = _settings.GetBaseUrl(AppFunction.GetLedger)!;

        await RunSessionAsync(AppFunction.GetLedger, "Đang lấy dữ liệu sổ cái...", async task =>
        {
            var ledger = await _service.GetLedgerOnlyAsync(
                req, baseUrl, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.GetLedger));

            // Chỉ tác vụ này có số sổ cái — không ghép với QR của tác vụ khác.
            task.SetResult(new RunSessionResult(ledger, null, req.From, req.To));
            task.CompletedStatus = "Đã lấy dữ liệu sổ cái.";
        });
    }

    private async void ExecuteGetQr()
    {
        if (!TryGetRequest(out var req)) return;

        var baseUrl = _settings.GetBaseUrl(AppFunction.GetQr)!;

        await RunSessionAsync(AppFunction.GetQr, "Đang lấy dữ liệu QR Code...", async task =>
        {
            var qr = await _service.GetQrOnlyAsync(
                req, baseUrl, task.SetStatus, task.ActiveControl,
                _settings.IsHeadless(AppFunction.GetQr));

            // Chỉ tác vụ này có số QR — không ghép với sổ cái của tác vụ khác.
            task.SetResult(new RunSessionResult(null, qr, req.From, req.To));
            task.CompletedStatus = "Đã lấy dữ liệu QR Code.";
        });
    }

    private async void ExecuteReconcile()
    {
        if (!TryGetRequest(out var req)) return;

        var range = (req.From, req.To);
        var rangeInUse = _reconciliationStartingRanges.Contains(range)
            || Sessions.SelectMany(s => s.Tasks).Any(t =>
                t.Function == AppFunction.Reconcile
                && t.Result is { From: var from, To: var to }
                && from == req.From && to == req.To);

        if (rangeInUse)
        {
            ReconcileNotice = "Thời gian này đã được đối chiếu hoặc đang trong quá trình đối chiếu, vui lòng chọn thời gian khác.";
            return;
        }

        _reconciliationStartingRanges.Add(range);

        var baseUrl = _settings.GetBaseUrl(AppFunction.Reconcile)!;

        try
        {
            await RunSessionAsync(AppFunction.Reconcile, "Đang kiểm tra dữ liệu...", async task =>
            {
                var result = await _service.RunAsync(
                    req, baseUrl, task.SetStatus, task.ActiveControl,
                    _settings.IsHeadless(AppFunction.Reconcile));

                task.SetResult(new RunSessionResult(result.LedgerTotal, result.QrTotal, req.From, req.To));
                task.CompletedStatus = result.Difference == 0
                    ? "Đã đối chiếu khớp."
                    : "Đối chiếu có chênh lệch.";
            });
            ReconcileNotice = string.Empty;
        }
        finally
        {
            _reconciliationStartingRanges.Remove(range);
        }
    }

    private async void ExecuteClearShift()
    {
        if (!TryGetRequest(out var req)) return;

        if (_showConfirm("Xác nhận", $"Thao tác sẽ xử lý từ {req.From:dd/MM/yyyy} đến {req.To:dd/MM/yyyy}.\n\nTiếp tục?") != MessageBoxResult.Yes)
            return;

        await RunSessionAsync(AppFunction.ClearShift, "Đang Clear sổ giao ca...", async task =>
        {
            var baseUrl = _settings.GetBaseUrl(AppFunction.ClearShift)!;

            await _service.ClearShiftAsync(req, baseUrl, task.SetStatus, task.ActiveControl,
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
            var baseUrl = _settings.GetBaseUrl(AppFunction.PrintShiftProductReport)!;
            var service = new ShiftProductReportService();
            await service.RunAsync(req, baseUrl, task.SetStatus, task.ActiveControl,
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

        var baseUrl = _settings.GetBaseUrl(AppFunction.ClearDebt)!;

        await RunSessionAsync(AppFunction.ClearDebt,
            $"Đang clear công nợ tháng {toDate:MM/yyyy}...", async task =>
        {
            var service = new ClearDebtService();
            var result = await service.RunAsync(request, baseUrl, task.SetStatus, task.ActiveControl,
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

        var baseUrl = _settings.GetBaseUrl(AppFunction.PrintDebtInvoice)!;

        await RunSessionAsync(AppFunction.PrintDebtInvoice, "Đang in hoá đơn công nợ...", async task =>
        {
            var service = new InvoicePrintingService();
            await service.PrintDebtInvoicesAsync(
                req,
                baseUrl,
                customerCode.Trim(),
                task.SetStatus,
                task.ActiveControl,
                documentType,
                _settings.IsHeadless(AppFunction.PrintDebtInvoice));

            task.CompletedStatus = "Đã in xong tất cả hoá đơn công nợ.";
        });
    }

    /// <summary>
    /// Chạy một chức năng trong PHIÊN DUY NHẤT (CurrentSession). Mỗi lần bấm Bắt
    /// đầu thêm một RunTask vào phiên — nhiều chức năng có thể chạy ĐỒNG THỜI,
    /// mỗi cái có Chrome/trạng thái/log/kết quả riêng.
    /// </summary>
    private async Task RunSessionAsync(
        AppFunction function,
        string initialStatus,
        Func<RunTask, Task> operation)
    {
        var session = EnsureSingleSession();

        if (ActiveTaskCount + _startingFunctions.Count >= MaxConcurrentTasks)
        {
            _showMessage($"Đang chạy tối đa {MaxConcurrentTasks} chức năng cùng lúc. " +
                         "Hãy đợi bớt hoặc dừng một chức năng.");
            return;
        }

        // Đánh dấu CHỈ trong giai đoạn khởi động: chờ khe profile + tạo RunTask.
        // Gỡ ngay khi task đã vào danh sách phiên (trước khi chạy operation) để
        // người dùng bấm tiếp sẽ mở thêm một lần chạy SONG SONG, chứ không chờ
        // lần trước xong. Mục đích duy nhất là chống cú bấm kép trong lúc chưa
        // có khe/Chrome cho lần này, tránh hai Chrome tranh cùng một khe.
        if (!_startingFunctions.Add(function)) return;
        NotifyRunStateChanged();

        try
        {
            // Khe profile có thể còn "nóng" (Chrome vừa đóng chưa nhả khoá) —
            // phải chờ BẤT ĐỒNG BỘ. Chờ đồng bộ ở đây chặn UI thread và chính
            // là lỗi "bấm liên tục thì treo" trước đây.
            var profileDirectory = await _profilePool.AcquireAsync();
            RunTask task;

            try
            {
                // Mỗi lần chạy một khe profile riêng: có thể chạy cùng chức năng
                // với hai tài khoản khác nhau, và Chrome không cho mở hai
                // persistent context trên cùng một thư mục profile.
                //
                // RunControl MỚI cho mỗi lần chạy: CancellationTokenSource chỉ
                // Cancel() được một lần nên không tái sử dụng giữa các chức năng
                // trong cùng phiên.
                var control = new RunControl
                {
                    Function = function,
                    ProfileDirectory = profileDirectory
                };

                var title = $"{function.DisplayName()} · {SelectedAccountName}";
                task = new RunTask(control, function, title, initialStatus)
                {
                    ProfileDirectory = profileDirectory
                };

                // Không còn nút đóng riêng trên dòng tác vụ: người dùng tích mục
                // rồi bấm nút đóng duy nhất của phiên (RunSession.CloseSelectedCommand).
                session.AddTask(task);
            }
            catch
            {
                // Không tạo được tác vụ — trả khe ngay để không rò profile.
                _profilePool.Release(profileDirectory);
                throw;
            }

            // Task đã nằm trong phiên → hết giai đoạn khởi động, cho phép bấm
            // thêm lần chạy khác ngay cả khi lần này vẫn đang chạy.
            _startingFunctions.Remove(function);
            NotifyRunStateChanged();

            await ExecuteTaskAsync(session, task, operation);
        }
        catch (Exception ex)
        {
            // Chỉ còn lỗi phát sinh trước lúc có tác vụ trong phiên. Không ném
            // tiếp: lỗi async không ai bắt sẽ làm sập ứng dụng.
            _showMessage($"Không khởi động được {function.DisplayName()}: {ex.Message}");
        }
        finally
        {
            // Đảm bảo gỡ cả khi hủy giữa chừng (ví dụ AcquireAsync bị huỷ).
            _startingFunctions.Remove(function);
            NotifyRunStateChanged();
        }
    }

    /// <summary>Chạy operation của tác vụ và hoàn tất nó (kể cả khi lỗi/bị dừng).</summary>
    private async Task ExecuteTaskAsync(
        RunSession session,
        RunTask task,
        Func<RunTask, Task> operation)
    {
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
            // Tác vụ có thể đã bị xoá khỏi phiên (tích rồi đóng) trong lúc
            // operation còn chạy. Khi đó không đụng vào trạng thái nữa, nhưng
            // vẫn phải Dispose RunControl vì không ai dùng token nữa.
            if (task.IsClosed)
            {
                task.Control?.Dispose();
            }
            else
            {
                // Chức năng có kết quả tóm tắt riêng (vd Clear công nợ) thì hiện nó;
                // còn lại dùng trạng thái kết thúc chung. Finish() cũng Dispose
                // RunControl vì từ đây không còn ai dùng token này.
                task.Finish(task.CompletedStatus ?? finalStatus);

                // Trả khe profile ngay khi tác vụ xong: trình duyệt đã đóng (service
                // đóng context trong finally của nó trước khi trả về), nên khe dùng
                // lại được cho lần chạy kế tiếp thay vì bị giữ tới lúc đóng dòng.
                ReleaseProfile(task);

                // Tác vụ đã xong vẫn nằm lại trong phiên cho tới khi được tích
                // chọn và đóng — kết quả cần xem được sau khi chạy.
            }

            NotifyRunStateChanged();
        }
    }

    /// <summary>
    /// Ứng dụng luôn có đúng một phiên: chưa có thì mở, đã có thì giữ nguyên.
    /// Phiên không bị xoá khi hết tác vụ — đóng hết chức năng chỉ để lại khung
    /// trống, sẵn sàng cho lần chạy kế tiếp.
    /// </summary>
    private RunSession EnsureSingleSession()
    {
        if (CurrentSession is { } current && Sessions.Contains(current))
            return current;

        if (Sessions.FirstOrDefault() is { } existing)
        {
            CurrentSession = existing;
            return existing;
        }

        var session = new RunSession(++_sessionCounter);
        session.CloseSelectedRequested += OnSessionCloseSelectedRequested;
        session.PropertyChanged += OnSessionPropertyChanged;

        Sessions.Insert(0, session);
        CurrentSession = session;
        NotifyRunStateChanged();

        return session;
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
    /// Xoá hẳn một tác vụ khỏi phiên: gỡ khỏi danh sách, đánh dấu đã đóng, nhả
    /// khe profile và buộc dừng nếu còn đang chạy. Trả false nếu tác vụ không
    /// còn trong phiên.
    /// </summary>
    private bool RemoveTaskCompletely(RunSession session, RunTask task)
    {
        if (!session.DetachTask(task)) return false;

        task.MarkClosed();
        ReleaseProfile(task);

        // Đóng tác vụ ĐANG chạy = dừng ngay: huỷ token + đóng trình duyệt, để
        // phía sau chỉ còn lệnh kết thúc của lần chạy tự dọn dẹp. Nhả khe trước
        // vì lần kết thúc muộn (if task.IsClosed) sẽ không nhả lại nữa.
        task.ForceStopFromOutside();
        return true;
    }

    /// <summary>
    /// Đóng các chức năng ĐANG ĐƯỢC TÍCH của phiên: đã xong thì xoá, đang chạy
    /// thì dừng ngay rồi xoá. Không tích gì thì không làm gì — không còn kiểu
    /// tự đóng các chức năng đã kết thúc. Phiên không bao giờ bị xoá, chỉ có thể
    /// trống đi khi mọi chức năng được đóng.
    /// </summary>
    private void CloseSelectedIn(RunSession session)
    {
        if (!Sessions.Contains(session)) return;
        if (session.SelectedTaskCount == 0) return;

        foreach (var task in session.Tasks.Where(t => t.IsSelected).ToList())
            RemoveTaskCompletely(session, task);

        session.ClearSelection();
        NotifyRunStateChanged();
    }

    /// <summary>Người dùng bấm nút đóng của một dòng phiên (sự kiện từ RunSession).</summary>
    private void OnSessionCloseSelectedRequested(object? sender, EventArgs e)
    {
        if (sender is not RunSession session) return;
        CloseSelectedIn(session);
    }

    /// <summary>
    /// Nút đóng "toàn cục": đóng các chức năng đang được tích ở mọi phiên.
    /// Không tích gì thì không đóng gì cả.
    /// </summary>
    private void ExecuteCloseSelectedTasks()
    {
        foreach (var session in Sessions.ToList())
            CloseSelectedIn(session);

        NotifyRunStateChanged();
    }

    /// <summary>
    /// (Không còn dùng khi chỉ có một phiên) Xoá hẳn một phiên khỏi danh sách.
    /// Giữ lại để dọn dẹp an toàn mọi tác vụ còn sót nếu về sau cần.
    /// </summary>
    private void CloseSessionSilently(RunSession session)
    {
        session.CloseSelectedRequested -= OnSessionCloseSelectedRequested;
        session.PropertyChanged -= OnSessionPropertyChanged;

        // Ghi nhớ trước khi xoá: ListBox có thể đẩy CurrentSession về null ngay
        // khi item bị bỏ khỏi ItemsSource, nên so sánh sau đó sẽ trượt.
        var wasCurrent = ReferenceEquals(CurrentSession, session);

        Sessions.Remove(session);

        foreach (var task in session.Tasks.ToList())
            RemoveTaskCompletely(session, task);

        if (wasCurrent || CurrentSession is null)
            CurrentSession = Sessions.FirstOrDefault();
    }

    /// <summary>
    /// Nút "Phiên mới" đã ẩn: ứng dụng luôn có đúng một phiên. Giữ lệnh để code
    /// cũ không vỡ; gọi vào cũng chỉ đảm bảo phiên duy nhất tồn tại.
    /// </summary>
    private void ExecuteNewSession() => EnsureSingleSession();

    /// <summary>
    /// Phiên đổi trạng thái bận/rảnh → cập nhật lại nhắc "chạy trong phiên nào",
    /// số phiên đang chạy và trạng thái bật/tắt của nút Bắt đầu.
    /// </summary>
    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(RunSession.IsBusy) or nameof(RunSession.ActiveTaskCount)
                                   or nameof(RunSession.CanCloseSelected))) return;

        Notify(nameof(CanStartRun));
        Notify(nameof(RunTargetText));
        Notify(nameof(IsRunning));
        Notify(nameof(ActiveSessionCount));
        Notify(nameof(ActiveTaskCount));
        Notify(nameof(HasSessions));
        Notify(nameof(CanCloseSelectedTasks));
        CommandManager.InvalidateRequerySuggested();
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

        // Làm mới tóm tắt + nút của từng dòng phiên: thêm/bớt tác vụ có thể không
        // đi qua AddTask/RemoveTask của phiên. Lúc này CurrentSession có thể còn
        // null nên gọi thẳng trên item, không dựa vào ListBox.
        foreach (var session in Sessions)
            session.RefreshTaskSummary();

        Notify(nameof(IsRunning));
        Notify(nameof(ActiveSessionCount));
        Notify(nameof(ActiveTaskCount));
        Notify(nameof(HasSessions));
        Notify(nameof(CanEditInputs));
        Notify(nameof(CanEditCustomerCode));
        Notify(nameof(CanCloseSelectedTasks));
        Notify(nameof(CanStartRun));
        Notify(nameof(RunTargetText));
        CommandManager.InvalidateRequerySuggested();
    }
    private bool TryGetRequest(out ReconciliationRequest request)
    {
        request = null!;

        // Ô ngày không còn tự chuẩn hoá lúc gõ, nên chấp nhận cả dạng ngắn
        // "1/5/2026 8:00"; sau khi parse thì căn lại hiển thị cho thống nhất.
        if (!TryParseFlexibleDate(FromDate, out var from)) return Fail("Ngày bắt đầu không đúng định dạng.");
        if (!TryParseFlexibleDate(ToDate, out var to)) return Fail("Ngày kết thúc không đúng định dạng.");
        if (from >= to) return Fail("Ngày bắt đầu phải nhỏ hơn ngày kết thúc.");
        if (string.IsNullOrWhiteSpace(UserName)) return Fail("Nhập tài khoản EGAS.");
        if (string.IsNullOrWhiteSpace(Password)) return Fail("Nhập mật khẩu EGAS.");

        NormalizeDates();

        request = new ReconciliationRequest(UserName.Trim(), Password, from, to);
        return true;
    }

    /// <summary>
    /// Lọc ký tự không hợp lệ khỏi ô ngày giờ — chỉ giữ chữ số và dấu phân tách
    /// (/ : . , - và khoảng trắng). Nhờ vậy người dùng không thể gõ chữ cái vào
    /// ô ngày. Đồng thời chặn độ dài từng phần: ngày/tháng/giờ/phút tối đa 2
    /// chữ số, năm tối đa 4 — dư số tự bị bỏ, dấu phân tách giữ nguyên.
    /// </summary>
    private static string SanitizeDateInput(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new System.Text.StringBuilder(text.Length);
        int segmentDigits = 0, slashes = 0;
        var seenSpace = false;

        foreach (var ch in text)
        {
            if (char.IsDigit(ch))
            {
                // Một phần (ngày, tháng, năm, giờ, phút, giây) bắt đầu ngay sau
                // dấu phân tách. Riêng năm — phần số thứ ba của phần ngày, trước
                // khoảng trắng — được 4 chữ số; mọi phần khác tối đa 2.
                var isYear = !seenSpace && slashes >= 2;
                segmentDigits++;
                if (segmentDigits > (isYear ? 4 : 2)) continue;

                sb.Append(ch);
            }
            else if (ch is '/' or ':' or '.' or ',' or '-' or ' ')
            {
                sb.Append(ch);
                segmentDigits = 0;
                if (ch == '/') slashes++;
                if (ch == ' ') seenSpace = true;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Parse ngày giờ theo nhiều dạng người dùng hay nhập, rồi trả về theo đúng
    /// định dạng chuẩn. Hỗ trợ "dd/MM/yyyy" (mặc định 00:00), "dd/MM/yyyy HH:mm"
    /// và "dd/MM/yyyy HH:mm:ss"; ngày/tháng/giờ/phút thiếu số 0 đứng đầu vẫn đúng.
    /// </summary>
    private static bool TryParseFlexibleDate(string? text, out DateTime date)
    {
        date = default;

        if (string.IsNullOrWhiteSpace(text)) return false;

        // Tách ngày và giờ (nếu có) — chấp nhận khoảng trắng làm dấu phân tách.
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 2) return false;

        var datePart = parts[0].Replace('-', '/').Replace('.', '/');
        var timePart = parts.Length == 2 ? parts[1] : string.Empty;

        if (!TryParseDayMonthYear(datePart, out var day, out var month, out var year))
            return false;

        int hour = 0, minute = 0, second = 0;
        if (timePart.Length > 0)
        {
            var timeSegments = timePart.Split(':');
            if (timeSegments.Length is < 1 or > 3) return false;

            if (!int.TryParse(timeSegments[0], out hour)) return false;
            if (timeSegments.Length >= 2 && !int.TryParse(timeSegments[1], out minute)) return false;
            if (timeSegments.Length >= 3 && !int.TryParse(timeSegments[2], out second)) return false;
        }

        try
        {
            date = new DateTime(year, month, day, hour, minute, second);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>Parse "dd/MM/yyyy" (phân tách bằng '/'); ngày/tháng có thể bỏ số 0.</summary>
    private static bool TryParseDayMonthYear(string text, out int day, out int month, out int year)
    {
        day = month = year = 0;

        var segments = text.Split('/');
        if (segments.Length != 3) return false;

        return int.TryParse(segments[0], out day)
               && int.TryParse(segments[1], out month)
               && int.TryParse(segments[2], out year);
    }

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
        var current = TryParseFlexibleDate(FromDate, out var dt) ? dt : DateTime.Now;
        var selected = _dialogService.ShowDatePicker(current);
        if (selected.HasValue)
            FromDate = selected.Value.ToString(DateFormat);
    }

    private void ExecutePickToDate()
    {
        var current = TryParseFlexibleDate(ToDate, out var dt) ? dt : DateTime.Now;
        var selected = _dialogService.ShowDatePicker(current);
        if (selected.HasValue)
            ToDate = selected.Value.ToString(DateFormat);
    }

    /// <summary>
    /// Nút ▲/▼ cạnh "Từ ngày": tham số "+1"/"-1" để tăng/giảm đúng một ngày.
    /// Giữ nguyên giờ:phút; ô đang dở dang thì lấy mốc hiện tại rồi mới cộng trừ
    /// nên vẫn bấm được ngay cả khi chưa nhập gì.
    /// </summary>
    private void StepFromDate(string? direction)
        => StepDateField(ref _fromDate, nameof(FromDate), direction);

    private void StepToDate(string? direction)
        => StepDateField(ref _toDate, nameof(ToDate), direction);

    private void StepDateField(ref string field, string propertyName, string? direction)
    {
        if (direction is not ("+1" or "-1")) return;

        var days = direction == "+1" ? 1 : -1;
        var current = TryParseFlexibleDate(field, out var parsed) ? parsed : DateTime.Now;

        SetProperty(ref field, current.AddDays(days).ToString(DateFormat), propertyName);
    }
}
