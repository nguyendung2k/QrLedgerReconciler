using Microsoft.Playwright;
using QrLedgerReconciler.Services;
using System;
using System.IO;

namespace QrLedgerReconciler.Infrastructure;

/// <summary>
/// Centralizes Playwright browser/context creation.
///
/// Strategy:
/// 1. Prefer Google Chrome installed on the machine.
/// 2. If Chrome cannot be launched, fallback to the bundled Playwright Chromium
///    located in "playwright-browsers" beside the application.
/// 3. Keeps all browser launch configuration in one place.
///
/// Browser priority:
///     Google Chrome -> Playwright Chromium
/// </summary>
internal static class BrowserContextFactory
{
    public const float DefaultTimeoutMs = 60_000;

    /// <summary>
    /// Giới hạn thời gian chờ đóng trình duyệt ở khối finally. Chrome bình thường
    /// đóng trong ~1 giây; quá hạn này nghĩa là nó đã treo, không nên chặn UI.
    /// </summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(15);

    // SlowMo làm mỗi hành động của Playwright (click/fill/goto/select...) chậm
    // thêm khoảng này. Đặt 0 để chạy nhanh nhất có thể — các luồng đã tự chờ
    // bằng WaitForSelector/WaitForLoadState thay vì dựa vào SlowMo.
    public const int BrowserSlowMoMs = 0;

    private const string ChromeChannel = "chrome";
    private const string BrowserDirectoryName = "playwright-browsers";

    /// <summary>
    /// Thư mục profile mặc định của ứng dụng. Dùng persistent context để cookie,
    /// session đăng nhập EGAS và các thiết lập trình duyệt được giữ lại giữa các
    /// lần chạy. Cố ý KHÔNG dùng profile Chrome của người dùng
    /// (%LOCALAPPDATA%\Google\Chrome\User Data) để tránh xung đột khoá profile
    /// khi người dùng đang mở Chrome.
    ///
    /// Mỗi lần chạy truyền thư mục profile riêng qua
    /// <see cref="RunControl.ProfileDirectory"/> — trong một phiên có thể có
    /// nhiều lần chạy song song, và Chrome không cho mở hai persistent context
    /// trên cùng một thư mục.
    /// </summary>
    private static string DefaultProfileDirectory => ProfileSlotPool.DefaultDirectory;

    private static string ResolveProfileDirectory(RunControl? control)
        => string.IsNullOrWhiteSpace(control?.ProfileDirectory)
            ? DefaultProfileDirectory
            : control.ProfileDirectory;

    /// <summary>
    /// Runs an operation using the persistent browser profile of the session
    /// carried by <paramref name="control"/> (or the default profile).
    /// </summary>
    /// <param name="control">
    /// Nếu truyền vào, "Dừng toàn bộ" sẽ đóng trình duyệt ngay lập tức: lệnh
    /// Playwright đang chờ ném PlaywrightException và được dịch thành
    /// OperationCanceledException để tầng gọi coi là huỷ chủ động, không phải lỗi.
    /// </param>
    public static async Task<T> RunAsync<T>(
        Func<IBrowserContext, Task<T>> action,
        bool headless = false,
        RunControl? control = null)
    {
        ArgumentNullException.ThrowIfNull(action);

        using var playwright = await Playwright.CreateAsync();

        var profileDirectory = ResolveProfileDirectory(control);

        Directory.CreateDirectory(profileDirectory);

        var context = await LaunchPersistentContextAsync(playwright, headless, profileDirectory);

        context.SetDefaultTimeout(DefaultTimeoutMs);

        // Force stop: đóng context trên thread pool để không chặn UI thread
        // trong lúc Cancel() phát callback (callback chạy đồng bộ trên thread gọi).
        using var registration = control?.Token.Register(() =>
        {
            if (!control.ForceStopRequested) return;

            _ = Task.Run(async () =>
            {
                try { await context.CloseAsync(); }
                catch { /* context đã đóng / đang đóng */ }
            });
        });

        try
        {
            // Đã bấm Dừng toàn bộ trong lúc khởi động trình duyệt.
            control?.ThrowIfStopped();

            return await action(context);
        }
        catch (PlaywrightException) when (control?.ForceStopRequested == true)
        {
            throw new OperationCanceledException(control.Token);
        }
        finally
        {
            // Không chờ vô hạn: nếu Chrome treo, CloseAsync không bao giờ trả về
            // và RunSessionAsync không bao giờ thoát finally → toàn bộ UI bị
            // khoá vĩnh viễn. Hết hạn thì bỏ qua, tác vụ Playwright sẽ tự dọn.
            try { await context.CloseAsync().WaitAsync(CloseTimeout); }
            catch { /* force stop đã đóng trước đó / quá hạn / context đã dispose */ }
        }
    }

    /// <summary>
    /// Runs an operation using a new Playwright browser context.
    /// </summary>
    public static Task RunAsync(
        Func<IBrowserContext, Task> action,
        bool headless = false,
        RunControl? control = null)
    {
        ArgumentNullException.ThrowIfNull(action);

        return RunAsync(async context =>
        {
            await action(context);
            return true;
        }, headless, control);
    }

    /// <summary>
    /// Launches Chrome/Chromium with a persistent profile directory.
    /// </summary>
    private static async Task<IBrowserContext> LaunchPersistentContextAsync(
        IPlaywright playwright,
        bool headless,
        string profileDirectory)
    {
        try
        {
            return await playwright.Chromium.LaunchPersistentContextAsync(
                profileDirectory,
                new BrowserTypeLaunchPersistentContextOptions
                {
                    Headless = headless,
                    Channel = ChromeChannel,
                    SlowMo = BrowserSlowMoMs,
                    IgnoreHTTPSErrors = true,
                    Args = new[]
                    {
                        "--force-renderer-accessibility",
                        "--kiosk-printing"
                    }
                });
        }
        catch (PlaywrightException chromeException)
        {
            try
            {
                return await LaunchBundledChromiumPersistentAsync(
                    playwright, headless, profileDirectory);
            }
            catch (Exception chromiumException)
            {
                throw new InvalidOperationException(
                    BuildBrowserLaunchErrorMessage(
                        chromeException,
                        chromiumException),
                    chromiumException);
            }
        }
    }

    /// <summary>
    /// Launches the Playwright Chromium bundled with the application
    /// using a persistent profile directory.
    /// </summary>
    private static async Task<IBrowserContext> LaunchBundledChromiumPersistentAsync(
        IPlaywright playwright,
        bool headless,
        string profileDirectory)
    {
        var browserDirectory = Path.Combine(
            AppContext.BaseDirectory,
            BrowserDirectoryName);

        if (!Directory.Exists(browserDirectory))
        {
            throw new DirectoryNotFoundException(
                $"Không tìm thấy Chromium dự phòng của Playwright.\n\n" +
                $"Đường dẫn:\n{browserDirectory}\n\n" +
                "Hãy đảm bảo thư mục 'playwright-browsers' " +
                "được đóng gói cùng ứng dụng.");
        }

        Environment.SetEnvironmentVariable(
            "PLAYWRIGHT_BROWSERS_PATH",
            browserDirectory);

        return await playwright.Chromium.LaunchPersistentContextAsync(
            profileDirectory,
            new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = headless,
                SlowMo = BrowserSlowMoMs,
                IgnoreHTTPSErrors = true,
                Args = new[]
                {
                    "--force-renderer-accessibility"
                }
            });
    }

    /// <summary>
    /// Creates a useful error message when both Chrome
    /// and the bundled Chromium fail to launch.
    /// </summary>
    private static string BuildBrowserLaunchErrorMessage(
        Exception chromeException,
        Exception chromiumException)
    {
        return
            "Không thể khởi động trình duyệt cho EGAS.\n\n" +

            "Ưu tiên 1 - Google Chrome:\n" +
            $"{chromeException.Message}\n\n" +

            "Ưu tiên 2 - Playwright Chromium:\n" +
            $"{chromiumException.Message}\n\n" +

            "Kiểm tra:\n" +
            "1. Google Chrome đã được cài đặt trên máy.\n" +
            "2. Nếu không có Chrome, thư mục 'playwright-browsers' " +
            "phải nằm cạnh file EXE.\n" +
            "3. Không xóa thư mục '.playwright' trong bộ cài.";
    }
}