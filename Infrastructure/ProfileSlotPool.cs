using System;
using System.Collections.Generic;
using System.IO;

namespace QrLedgerReconciler.Infrastructure;

/// <summary>
/// Cấp phát thư mục profile Chrome cho từng phiên chạy song song.
///
/// Chrome/Playwright chỉ cho mở MỘT persistent context trên cùng một thư mục
/// profile, nên mỗi phiên cần một thư mục riêng. Pool dùng lại các "khe" theo
/// thứ tự từ nhỏ đến lớn: phiên đầu tiên nhận "chrome-profile" (thư mục cũ,
/// giữ nguyên cookie/đăng nhập đã lưu), các phiên tiếp theo nhận
/// "chrome-profile-2", "chrome-profile-3", ...
///
/// Giữ số khe nhỏ nhất có thể để không sinh vô số thư mục profile trên đĩa.
/// </summary>
internal sealed class ProfileSlotPool
{
    private const string RootFolderName = "QrLedgerReconciler";
    private const string LegacyProfileFolderName = "chrome-profile";

    /// <summary>Các khe đang được phiên nào đó sử dụng.</summary>
    private readonly HashSet<int> _used = new();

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
            var slot = 0;
            while (_used.Contains(slot)) slot++;
            _used.Add(slot);
            return DirectoryForSlot(slot);
        }
    }

    /// <summary>Trả khe về pool sau khi phiên chạy xong (hoặc thất bại).</summary>
    public void Release(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;

        var slot = SlotForDirectory(directory);
        if (slot < 0) return;

        lock (_used) _used.Remove(slot);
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
