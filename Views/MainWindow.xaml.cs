using QrLedgerReconciler.Services;
using QrLedgerReconciler.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace QrLedgerReconciler.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();

        var dialogService = new DialogService();
        var accountStore = AccountStore.Load();
        var settings = SettingsStore.Load();

        _viewModel = new MainViewModel(
            message => Controls.ModernDialog.ShowInfo(this, "Thông báo", message),
            (title, message) => Controls.ModernDialog.ShowConfirm(this, title, message)
                ? MessageBoxResult.Yes
                : MessageBoxResult.No,
            dialogService,
            accountStore,
            settings,
            this
        );

        DataContext = _viewModel;
    }

    /// <summary>
    /// Rời ô ngày giờ thì mới căn lại về "dd/MM/yyyy HH:mm". Trong lúc đang gõ
    /// tuyệt đối không sửa nội dung: tự thêm số 0 khi gõ "1" sẽ chặn luôn việc
    /// gõ chữ số thứ hai.
    /// </summary>
    private void OnDateFieldLostFocus(object sender, RoutedEventArgs e)
        => _viewModel.NormalizeDates();
}