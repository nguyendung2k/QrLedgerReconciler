using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
    /// sinh vô số thư mục profile. Chạm trần thì dùng lại khe lâu nhất (chấp
    /// nhận rủi ro khoá profile rất nhỏ thay vì phình ổ đĩa mãi).
    /// </summary>
    private const int MaxSlots = 8;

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

    /// <summary>Lấy một khe profile còn trống và trả về đường dẫn thư mục của nó.</summary>
    public string Acquire()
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

                _releasedAt.Remove(slot);
                _used.Add(slot);
                return DirectoryForSlot(slot);
            }

            // Tất cả khe còn "nóng" (vừa trả) — dùng khe đã nguội lâu nhất.
            var fallback = Enumerable
                .Range(0, MaxSlots)
                .Where(slot => !_used.Contains(slot))
                .OrderBy(slot => _releasedAt.TryGetValue(slot, out var at) ? at : DateTime.MinValue)
                .FirstOrDefault();

            _releasedAt.Remove(fallback);
            _used.Add(fallback);
            return DirectoryForSlot(fallback);
        }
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
