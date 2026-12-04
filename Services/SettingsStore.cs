using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QrLedgerReconciler.Models;

namespace QrLedgerReconciler.Services;

/// <summary>
/// Đọc/ghi cấu hình ứng dụng (không phải tài khoản) vào
/// <c>%LocalAppData%\QrLedgerReconciler\settings.json</c>.
///
/// Chứa hai loại cấu hình:
///   - Danh sách chức năng "chạy ẩn" (headless) — chạy không mở cửa sổ Chrome.
///   - Địa chỉ máy chủ EGAS (base URL) cho TỪNG chức năng. Mỗi chức năng có thể
///     trỏ tới một máy EGAS khác nhau; chức năng chưa cấu hình URL sẽ không
///     chạy được cho tới khi người dùng nhập ở màn Quản lý tài khoản → Cài đặt.
/// </summary>
public sealed class SettingsStore
{
    private static readonly AppFunction[] HeadlessCandidates = AppFunctionExtensions.AllFunctions.ToArray();
    private static readonly AppFunction[] BaseUrlCandidates = AppFunctionExtensions.AllFunctions.ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string FilePath { get; }

    /// <summary>Các chức năng được bật "chạy ẩn" (headless).</summary>
    public HashSet<AppFunction> HeadlessFunctions { get; } = new();

    /// <summary>Base URL EGAS đã chuẩn hoá cho từng chức năng (key đã cấu hình).</summary>
    private readonly Dictionary<AppFunction, string> _baseUrls = new();

    private SettingsStore(string filePath)
    {
        FilePath = filePath;
    }

    /// <summary>Tạo store và nạp cấu hình từ đĩa (không có file thì để rỗng).</summary>
    public static SettingsStore Load()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "QrLedgerReconciler");

        var store = new SettingsStore(Path.Combine(dir, "settings.json"));

        try
        {
            store.LoadFromDisk();
        }
        catch (Exception)
        {
            // File hỏng/không đọc được: giữ file cũ, chạy với cấu hình rỗng.
            store.BackupCorruptFile();
        }

        return store;
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(FilePath))
            return;

        var json = File.ReadAllText(FilePath);
        var data = JsonSerializer.Deserialize<SettingsFile>(json, JsonOptions);

        if (data?.HeadlessFunctions is not null)
        {
            foreach (var function in data.HeadlessFunctions)
            {
                if (HeadlessCandidates.Contains(function))
                    HeadlessFunctions.Add(function);
            }
        }

        if (data?.EgasBaseUrls is not null)
        {
            foreach (var (function, url) in data.EgasBaseUrls)
            {
                if (!BaseUrlCandidates.Contains(function)) continue;

                var (ok, normalized, _) = NormalizeBaseUrl(url);
                if (ok && normalized is not null)
                    _baseUrls[function] = normalized;
            }
        }
    }

    private void BackupCorruptFile()
    {
        HeadlessFunctions.Clear();
        _baseUrls.Clear();

        try
        {
            if (File.Exists(FilePath))
                File.Copy(FilePath, FilePath + $".bak-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
        }
        catch
        {
            // Không sao lưu được thì thôi.
        }
    }

    /// <summary>Chức năng có được chạy ẩn không.</summary>
    public bool IsHeadless(AppFunction function) => HeadlessFunctions.Contains(function);

    /// <summary>Bật/tắt chạy ẩn cho một chức năng (chỉ các chức năng đọc được hỗ trợ).</summary>
    public void SetHeadless(AppFunction function, bool on)
    {
        if (on)
            HeadlessFunctions.Add(function);
        else
            HeadlessFunctions.Remove(function);
    }

    /// <summary>Các chức năng có thể bật chạy ẩn (để UI liệt kê checkbox).</summary>
    public static IReadOnlyList<AppFunction> HeadlessCandidatesList => HeadlessCandidates;

    // ----- Base URL theo chức năng -----

    /// <summary>True khi chức năng đã có base URL hợp lệ (chạy được).</summary>
    public bool HasBaseUrl(AppFunction function) => _baseUrls.ContainsKey(function);

    /// <summary>Base URL đã chuẩn hoá của chức năng, hoặc null nếu chưa cấu hình.</summary>
    public string? GetBaseUrl(AppFunction function)
        => _baseUrls.TryGetValue(function, out var url) ? url : null;

    /// <summary>
    /// Ghi base URL đã chuẩn hoá cho một chức năng. Truyền null/rỗng để xoá cấu
    /// hình (chức năng trở lại trạng thái "chưa cấu hình"). Không tự chuẩn hoá —
    /// người gọi dùng <see cref="NormalizeBaseUrl"/> trước khi ghi.
    /// </summary>
    public void SetBaseUrl(AppFunction function, string? normalizedUrl)
    {
        if (string.IsNullOrWhiteSpace(normalizedUrl))
            _baseUrls.Remove(function);
        else
            _baseUrls[function] = normalizedUrl;
    }

    /// <summary>
    /// Chuẩn hoá base URL người dùng nhập: thêm scheme nếu thiếu, loại bỏ
    /// path/query/fragment (người dùng dán nhầm URL trang, vd
    /// ".../UHome/UHome.aspx"), chỉ nhận http/https. Trả về lỗi tiếng Việt để
    /// UI hiện trực tiếp.
    /// </summary>
    public static (bool ok, string? normalized, string? error) NormalizeBaseUrl(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return (false, null, "URL không được để trống.");

        // Người dùng hay chỉ gõ "192.168.1.101" — mặc định là http.
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return (false, null, "URL không hợp lệ.");

        if (uri.Scheme is not ("http" or "https"))
            return (false, null, "URL phải bắt đầu bằng http:// hoặc https://.");

        if (string.IsNullOrWhiteSpace(uri.Host))
            return (false, null, "URL thiếu địa chỉ máy chủ.");

        // "abc", "ftp://x", "10.0.0.5:8080/a" đều tự thêm http:// thành host
        // hợp lệ — chặn thêm: máy chủ phải là IP hoặc tên miền có dấu chấm.
        if (!uri.Host.Contains('.') && uri.Host != "localhost")
            return (false, null, "Địa chỉ máy chủ không hợp lệ (cần IP hoặc tên miền, vd 192.168.1.101).");

        // Chỉ giữ scheme + host + port: code sẽ tự ghép đường dẫn trang con.
        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return (true, $"{uri.Scheme}://{uri.Host}{port}", null);
    }

    /// <summary>Lưu ra đĩa (ghi temp rồi replace để tránh hỏng file khi crash).</summary>
    public void Save()
    {
        var data = new SettingsFile
        {
            HeadlessFunctions = HeadlessFunctions.ToList(),
            EgasBaseUrls = new Dictionary<AppFunction, string>(_baseUrls),
        };

        var json = JsonSerializer.Serialize(data, JsonOptions);

        var dir = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(dir);

        var tempPath = FilePath + ".tmp";
        File.WriteAllText(tempPath, json, Encoding.UTF8);

        if (File.Exists(FilePath))
            File.Replace(tempPath, FilePath, null);
        else
            File.Move(tempPath, FilePath);
    }

    private sealed class SettingsFile
    {
        public List<AppFunction>? HeadlessFunctions { get; set; }
        public Dictionary<AppFunction, string>? EgasBaseUrls { get; set; }
    }
}