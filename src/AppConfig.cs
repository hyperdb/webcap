using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Webcap;

internal sealed class ConfigException(string message) : Exception(message);

internal sealed class AppConfig
{
    public const string FileName = "webcap.json";
    private const string DefaultSaveDirectory = @"{MyPictures}\webcap";
    private const string DefaultFileNameFormat = "{host}_{yyyyMMdd_HHmmss}_{size}";

    public string? SaveDirectory { get; set; } = DefaultSaveDirectory;
    public string? FileNameFormat { get; set; } = DefaultFileNameFormat;
    public Dictionary<string, int>? Widths { get; set; }
    public bool FullPage { get; set; } = true;
    public int ViewportHeight { get; set; } = 900;
    public int MaxHeight { get; set; } = 30000;
    public double DeviceScaleFactor { get; set; } = 1;
    public string? ImageFormat { get; set; } = "png";
    public int JpegQuality { get; set; } = 90;
    public bool ScrollForLazyLoad { get; set; } = true;
    public int WaitAfterLoadMs { get; set; } = 1000;
    public int TimeoutSeconds { get; set; } = 30;
    public string? ColorScheme { get; set; } = "light";
    public string? UserAgent { get; set; }
    public bool OpenFolderAfterCapture { get; set; }

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, FileName);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppConfig Load()
    {
        string path = FilePath;
        AppConfig? cfg = null;
        if (!File.Exists(path))
        {
            TryWriteDefault(path);
        }
        else
        {
            try
            {
                cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new ConfigException($"設定ファイルの書式が正しくありません。\n{path}\n\n{ex.Message}");
            }
        }
        cfg ??= new AppConfig();
        cfg.Validate();
        return cfg;
    }

    private static void TryWriteDefault(string path)
    {
        try
        {
            using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream("webcap.default.json");
            if (s == null) return;
            using var fs = File.Create(path);
            s.CopyTo(fs);
        }
        catch
        {
            // 書き込めない場所 (Program Files など) でも既定値で動作させる
        }
    }

    private void Validate()
    {
        if (Widths == null || Widths.Count == 0)
            Widths = new() { ["S"] = 480, ["M"] = 768, ["L"] = 1280 };
        foreach (var (key, w) in Widths)
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new ConfigException("widths のキー名が空です。");
            if (w is < 100 or > 10000)
                throw new ConfigException($"widths の値が不正です: \"{key}\": {w} (100 ～ 10000)");
        }
        if (ViewportHeight is < 100 or > 10000)
            throw new ConfigException($"viewportHeight の値が不正です: {ViewportHeight} (100 ～ 10000)");
        if (MaxHeight < 100)
            throw new ConfigException($"maxHeight の値が不正です: {MaxHeight} (100 以上)");
        if (DeviceScaleFactor is < 0.25 or > 4)
            throw new ConfigException($"deviceScaleFactor の値が不正です: {DeviceScaleFactor} (0.25 ～ 4)");
        if (JpegQuality is < 1 or > 100)
            throw new ConfigException($"jpegQuality の値が不正です: {JpegQuality} (1 ～ 100)");
        if (TimeoutSeconds < 1)
            throw new ConfigException($"timeoutSeconds の値が不正です: {TimeoutSeconds} (1 以上)");
        if (WaitAfterLoadMs < 0)
            throw new ConfigException($"waitAfterLoadMs の値が不正です: {WaitAfterLoadMs} (0 以上)");
        _ = IsJpeg;
        _ = PreferredColorScheme;
        ResolveSaveDirectory();
    }

    public bool IsJpeg => (ImageFormat ?? "png").Trim().ToLowerInvariant() switch
    {
        "png" or "" => false,
        "jpeg" or "jpg" => true,
        _ => throw new ConfigException($"imageFormat の値が不正です: \"{ImageFormat}\" (\"png\" または \"jpeg\")"),
    };

    public Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme PreferredColorScheme => (ColorScheme ?? "light").Trim().ToLowerInvariant() switch
    {
        "light" or "" => Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Light,
        "dark" => Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Dark,
        "auto" => Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Auto,
        _ => throw new ConfigException($"colorScheme の値が不正です: \"{ColorScheme}\" (\"light\" / \"dark\" / \"auto\")"),
    };

    public string Extension => IsJpeg ? ".jpg" : ".png";

    /// <summary>"S,L" のような指定から widths の部分集合を作る (キーは大文字小文字を区別しない)</summary>
    public List<KeyValuePair<string, int>> SelectWidths(string? spec)
    {
        var all = Widths!.ToList();
        if (string.IsNullOrWhiteSpace(spec)) return all;

        var result = new List<KeyValuePair<string, int>>();
        foreach (string part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var hit = all.FirstOrDefault(p => string.Equals(p.Key, part, StringComparison.OrdinalIgnoreCase));
            if (hit.Key != null)
            {
                if (!result.Contains(hit)) result.Add(hit);
            }
            else if (int.TryParse(part, out int w) && w is >= 100 and <= 10000)
            {
                result.Add(new(w.ToString(CultureInfo.InvariantCulture), w)); // 幅を直接指定
            }
            else
            {
                throw new ConfigException(
                    $"サイズの指定が不正です: \"{part}\"\n設定ファイルの widths のキー ({string.Join(", ", all.Select(p => p.Key))}) または幅の数値を指定してください。");
            }
        }
        return result;
    }

    /// <summary>保存先フォルダの絶対パス</summary>
    public string ResolveSaveDirectory()
    {
        string dir = string.IsNullOrWhiteSpace(SaveDirectory) ? DefaultSaveDirectory : SaveDirectory;
        dir = Regex.Replace(dir, @"\{(\w+)\}", m =>
            Enum.TryParse(m.Groups[1].Value, ignoreCase: true, out Environment.SpecialFolder folder)
                ? Environment.GetFolderPath(folder)
                : throw new ConfigException($"saveDirectory の特殊フォルダ名が不明です: {m.Value}"));
        dir = Environment.ExpandEnvironmentVariables(dir);
        if (!Path.IsPathRooted(dir))
            dir = Path.Combine(AppContext.BaseDirectory, dir);
        return Path.GetFullPath(dir);
    }

    /// <summary>重複しない保存ファイルパスを作る</summary>
    public string BuildOutputPath(DateTime now, Uri url, string sizeKey, int width)
    {
        string format = string.IsNullOrWhiteSpace(FileNameFormat) ? DefaultFileNameFormat : FileNameFormat;
        string name;
        try
        {
            name = Regex.Replace(format, @"\{([^{}]+)\}", m => m.Groups[1].Value.ToLowerInvariant() switch
            {
                "host" => url.IsFile ? "file" : url.Host,
                "size" => sizeKey,
                "width" => width.ToString(CultureInfo.InvariantCulture),
                _ => now.ToString(m.Groups[1].Value, CultureInfo.InvariantCulture),
            });
        }
        catch (FormatException)
        {
            throw new ConfigException($"fileNameFormat の日時書式が不正です: \"{format}\"");
        }

        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0) name = "webcap";

        string dir = ResolveSaveDirectory();
        Directory.CreateDirectory(dir);

        string ext = Extension;
        string path = Path.Combine(dir, name + ext);
        for (int i = 1; File.Exists(path); i++)
            path = Path.Combine(dir, $"{name}_{i}{ext}");
        return path;
    }
}
