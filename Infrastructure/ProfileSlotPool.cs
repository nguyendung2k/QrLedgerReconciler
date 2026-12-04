using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace QrLedgerReconciler.Infrastructure;

/// <summary>
/// Cấp phát thư mục profile Chrome cho từng lần chạy.
///
/// Chrome/Playwright chỉ cho mở MỘT persistent context trên cùng một thư mục
/// profile, mà trong một phiên có thể chạy nhiều chức năng cùng lúc — nên mỗi
/// lần chạy cần một thư mục riêng. Pool dùng lại các "khe" theo thứ tự từ nhỏ
/// đến lớn: lần chạy đầu nhận "chrome-profile" (thư mục cũ, giữ nguyên cookie
/// đã lưu), các lần tiếp theo nhận "chrome-profile-2", "chrome-profile-3", ...
///
/// Khe vừa được trả về chưa dùng lại ngay: Chrome có thể còn đang thoát và giữ
/// khoá thư mục (BrowserContextFactory chờ tối đa 15 giây rồi bỏ qua), nên có
/// một khoảng "nguội" trước khi khe được cấp lại.
///
/// Phải chờ khe nguội bằng <see cref="AcquireAsync"/> (bất đồng bộ). Tuyệt đối
/// không chờ bằng vòng lặp đồng bộ: hàm cấp khe chạy trên UI thread, chặn ở đây
/// là cả cửa sổ đứng hình — đó chính là lỗi "bấm liên tục thì treo".
/// </summary>
internal sealed class ProfileSlotPool
{
    private const string RootFolderName = "QrLedgerReconciler";
    private const string LegacyProfileFolderName = "chrome-profile";

    /// <summary>
    /// Thời gian nguội sau khi trả khe — khớp với thời gian tối đa
    /// BrowserContextFactory chờ Chrome đóng trước khi bỏ qua.
    /// </summary>
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Số khe tối đa được phép tạo. Thời gian nguội khiến khe vừa trả chưa dùng
    /// lại được ngay; nếu người dùng bấm dừng/chạy liên tục thì về lý thuyết sẽ
    /// sinh vô số thư mục profile. Trần này khớp trần chức năng chạy song song
    /// (MainViewModel.MaxConcurrentTasks) nên mỗi lần chạy luôn có một khe riêng.
    /// </summary>
    private const int MaxSlots = 8;

    /// <summary>
    /// Bước chờ nhỏ nhất khi khe trống còn nóng, tránh vòng lặp quay quá nhanh
    /// khi mốc nguội sát thời điểm hiện tại.
    /// </summary>
    private static readonly TimeSpan MinPollDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>Các khe đang được lần chạy nào đó sử dụng.</summary>
    private readonly HashSet<int> _used = new();

    /// <summary>Thời điểm trả khe gần nhất — khe mới chỉ dùng lại sau Cooldown.</summary>
    private readonly Dictionary<int, DateTime> _releasedAt = new();

    private static string RootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        RootFolderName);

    /// <summary>
    /// Thư mục profile mặc định (khe 0). Giữ nguyên tên cũ để không mất dữ liệu
    /// đăng nhập EGAS đã lưu của người dùng.
    /// </summary>
    public static string DefaultDirectory => Path.Combine(RootDirectory, LegacyProfileFolderName);

    /// <summary>
    /// Lấy một khe trống ĐANG NGUỘI. Nếu mọi khe trống đều còn "nóng", chờ tới
    /// khi khe có thể cấp lại được (tối đa <see cref="Cooldown"/>). Chờ là chờ
    /// bất đồng bộ nên UI không bị đơ. Hàm không bao giờ chặn UI thread.
    /// </summary>
    public async Task<string> AcquireAsync(CancellationToken token = default)
    {
        while (true)
        {
            lock (_used)
            {
                var now = DateTime.UtcNow;

                // Ưu tiên khe nhỏ nhất đã "nguội" để không sinh vô số thư mục.
                for (var slot = 0; slot < MaxSlots; slot++)
                {
                    if (_used.Contains(slot)) continue;
                    if (_releasedAt.TryGetValue(slot, out var releasedAt) && now - releasedAt < Cooldown)
                        continue;

                    return Take(slot);
                }
            }

            // Mọi khe trống đều vừa được trả trong Cooldown chưa lâu. Chờ bất
            // đồng bộ tới khi khe sớm nhất nguội — UI vẫn bấm/chạy bình thường.
            await Task.Delay(NextWait(), token);
        }
    }

    /// <summary>Thời gian chờ ngắn nhất cho tới khi có khe trống đang nguội.</summary>
    private TimeSpan NextWait()
    {
        lock (_used)
        {
            TimeSpan? best = null;

            for (var slot = 0; slot < MaxSlots; slot++)
            {
                if (_used.Contains(slot)) continue;
                if (!_releasedAt.TryGetValue(slot, out var releasedAt)) continue;

                var remaining = releasedAt + Cooldown - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    return MinPollDelay;

                if (best is null || remaining < best)
                    best = remaining;
            }

            // Không có khe trống nào (chỉ xảy ra nếu trần khe ≤ số chức năng chạy
            // song song) hoặc mốc nguội sát hiện tại → kiểm tra lại sau một nhịp.
            return best is { } wait && wait > MinPollDelay ? wait : MinPollDelay;
        }
    }

    /// <summary>
    /// Chiếm một khe đã xác định. Phải gọi bên trong lock(_used).
    /// </summary>
    private string Take(int slot)
    {
        _releasedAt.Remove(slot);
        _used.Add(slot);
        return DirectoryForSlot(slot);
    }

    /// <summary>Trả khe về pool sau khi lần chạy xong (hoặc thất bại).</summary>
    public void Release(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;

        var slot = SlotForDirectory(directory);
        if (slot < 0) return;

        lock (_used)
        {
            _used.Remove(slot);
            _releasedAt[slot] = DateTime.UtcNow;
        }
    }

    private static string DirectoryForSlot(int slot)
        => slot == 0
            ? DefaultDirectory
            : Path.Combine(RootDirectory, $"{LegacyProfileFolderName}-{slot + 1}");

    private static int SlotForDirectory(string directory)
    {
        var normalized = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        var legacy = Path.GetFullPath(DefaultDirectory).TrimEnd(Path.DirectorySeparatorChar);

        if (string.Equals(normalized, legacy, StringComparison.OrdinalIgnoreCase))
            return 0;

        var name = Path.GetFileName(normalized);
        var prefix = $"{LegacyProfileFolderName}-";

        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return -1;

        return int.TryParse(name.AsSpan(prefix.Length), out var number) && number >= 2
            ? number - 1
            : -1;
    }
}
