using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Webcap;

/// <summary>URL 入力欄・サイズ選択・プレビューを持つメイン画面。CLI 起動時は自動で撮影して閉じる</summary>
internal sealed class MainForm : Form
{
    private readonly AppConfig _config;
    private readonly IReadOnlyList<Uri>? _autoUrls;
    private readonly List<KeyValuePair<string, int>> _autoSizes;

    private readonly TextBox _urlBox = new() { Dock = DockStyle.Fill, Margin = new Padding(3, 4, 3, 3) };
    private readonly Button _captureButton = new() { Text = "キャプチャー", AutoSize = true, Margin = new Padding(3, 2, 3, 2) };
    private readonly FlowLayoutPanel _sizePanel = new() { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0) };
    private readonly List<(CheckBox Box, KeyValuePair<string, int> Size)> _sizeBoxes = [];
    private readonly LinkLabel _folderLink = new() { Text = "保存先を開く", AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(3, 6, 3, 3) };
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

    private PageCapturer? _capturer;
    private CancellationTokenSource? _cts;
    private bool _closeRequested;

    /// <summary>CLI 起動時の結果 (終了コード用)</summary>
    public int FailureCount { get; private set; }
    public List<string> Messages { get; } = [];

    public MainForm(AppConfig config, IReadOnlyList<Uri>? autoUrls, List<KeyValuePair<string, int>> autoSizes)
    {
        _config = config;
        _autoUrls = autoUrls;
        _autoSizes = autoSizes;

        Text = "webcap";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        Font = new Font("Yu Gothic UI", 9f);
        ClientSize = new Size(1100, 760);
        MinimumSize = new Size(560, 360);
        StartPosition = FormStartPosition.CenterScreen;

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(6, 6, 6, 2) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(new Label { Text = "URL", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 3) }, 0, 0);
        top.Controls.Add(_urlBox, 1, 0);
        top.Controls.Add(_captureButton, 2, 0);
        top.Controls.Add(new Label { Text = "サイズ", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 3) }, 0, 1);
        top.Controls.Add(_sizePanel, 1, 1);
        top.Controls.Add(_folderLink, 2, 1);

        var selected = new HashSet<string>(autoSizes.Select(s => s.Key));
        foreach (var size in config.Widths!)
        {
            var box = new CheckBox
            {
                Text = $"{size.Key} ({size.Value}px)",
                AutoSize = true,
                Checked = autoUrls == null || selected.Contains(size.Key),
                Margin = new Padding(3, 4, 12, 3),
            };
            _sizeBoxes.Add((box, size));
            _sizePanel.Controls.Add(box);
        }

        var statusStrip = new StatusStrip { SizingGrip = true };
        statusStrip.Items.Add(_status);

        Controls.Add(_webView);
        Controls.Add(top);
        Controls.Add(statusStrip);

        AcceptButton = _captureButton;
        _captureButton.Click += async (_, _) => await OnCaptureClickAsync();
        _folderLink.LinkClicked += (_, _) => OpenFolder(null);
        _urlBox.Text = autoUrls?.FirstOrDefault()?.AbsoluteUri ?? "";
        SetStatus("URL を入力して「キャプチャー」を押してください (Enter キーでも開始できます)");
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            await InitWebViewAsync();
        }
        catch (Exception ex)
        {
            string msg = $"WebView2 (Microsoft Edge) を初期化できませんでした。\n\n{ex.Message}";
            if (_autoUrls != null)
            {
                Messages.Add(msg);
                FailureCount++;
                Close();
            }
            else
            {
                MessageBox.Show(this, msg, "webcap", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }
            return;
        }

        if (_autoUrls != null)
        {
            await RunCapturesAsync(_autoUrls, _autoSizes);
            Close();
        }
        else
        {
            _urlBox.Focus();
        }
    }

    private async Task InitWebViewAsync()
    {
        // 閲覧データは exe の場所ではなくユーザーのローカルフォルダに置く (Program Files などでも動くように)
        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "webcap", "WebView2");
        var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
        await _webView.EnsureCoreWebView2Async(env);

        CoreWebView2 core = _webView.CoreWebView2;
        core.Settings.AreDefaultScriptDialogsEnabled = false; // alert などで止まらないように
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        if (!string.IsNullOrWhiteSpace(_config.UserAgent))
            core.Settings.UserAgent = _config.UserAgent;
        core.Profile.PreferredColorScheme = _config.PreferredColorScheme;
        core.IsMuted = true;
        core.NewWindowRequested += (_, e) => e.Handled = true; // ポップアップは開かない
        core.ScriptDialogOpening += (_, e) => e.Accept();

        _capturer = new PageCapturer(core, _config);
    }

    private async Task OnCaptureClickAsync()
    {
        if (_cts != null)
        {
            _cts.Cancel(); // 実行中なら中止
            return;
        }
        if (_capturer == null) return;

        if (!TryParseUrl(_urlBox.Text, out Uri? url))
        {
            MessageBox.Show(this, "URL が正しくありません。\n例: https://www.example.com/", "webcap", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _urlBox.Focus();
            return;
        }
        _urlBox.Text = url.AbsoluteUri;

        var sizes = _sizeBoxes.Where(b => b.Box.Checked).Select(b => b.Size).ToList();
        if (sizes.Count == 0)
        {
            MessageBox.Show(this, "サイズを1つ以上選んでください。", "webcap", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        await RunCapturesAsync([url], sizes);
    }

    private async Task RunCapturesAsync(IReadOnlyList<Uri> urls, List<KeyValuePair<string, int>> sizes)
    {
        if (_capturer == null) return;

        _cts = new CancellationTokenSource();
        SetBusy(true);
        var saved = new List<string>();
        var problems = new List<string>();
        try
        {
            foreach (Uri url in urls)
            {
                if (urls.Count > 1) _urlBox.Text = url.AbsoluteUri;
                DateTime timestamp = DateTime.Now; // 同じ URL の各サイズはファイル名の日時をそろえる
                foreach (var (key, width) in sizes)
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        CaptureResult r = await _capturer.CaptureAsync(url, key, width, timestamp, SetStatus, _cts.Token);
                        saved.Add(r.Path!);
                        string line = $"{r.Path} ({r.ImageWidth}x{r.ImageHeight})";
                        if (r.Note != null)
                        {
                            line += $" ※{r.Note}";
                            problems.Add($"{key} ({width}px): {r.Note}");
                        }
                        Messages.Add(line);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not ConfigException)
                    {
                        FailureCount++;
                        string msg = $"{url.AbsoluteUri} {key} ({width}px): {ex.Message}";
                        problems.Add(msg);
                        Messages.Add("失敗: " + msg);
                    }
                }
            }

            SetStatus(saved.Count > 0
                ? $"{saved.Count} 枚保存しました: {Path.GetDirectoryName(saved[0])}" + (problems.Count > 0 ? $"  (注意 {problems.Count} 件)" : "")
                : "保存できませんでした");
            if (problems.Count > 0 && _autoUrls == null)
                MessageBox.Show(this, string.Join("\n", problems), "webcap", MessageBoxButtons.OK,
                    saved.Count > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            if (saved.Count > 0 && _config.OpenFolderAfterCapture)
                OpenFolder(saved[^1]);
        }
        catch (OperationCanceledException)
        {
            SetStatus($"中止しました ({saved.Count} 枚保存済み)");
            Messages.Add("中止しました");
            FailureCount++;
        }
        catch (ConfigException ex)
        {
            SetStatus("設定エラー");
            Messages.Add(ex.Message);
            FailureCount++;
            if (_autoUrls == null)
                MessageBox.Show(this, ex.Message, "webcap", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            await _capturer.ResetEmulationAsync();
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
            if (_closeRequested && _autoUrls == null) BeginInvoke(Close); // CLI 起動時は OnShown 側で閉じる
        }
    }

    public static bool TryParseUrl(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? url)
    {
        text = text.Trim();
        url = null;
        if (text.Length == 0) return false;
        // ローカルの HTML ファイルも指定できるようにする
        if (Path.IsPathFullyQualified(text) && File.Exists(text))
        {
            url = new Uri(text);
            return true;
        }
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? u)) return false;
        if (u.Scheme is not ("http" or "https" or "file")) return false;
        url = u;
        return true;
    }

    private void SetBusy(bool busy)
    {
        _captureButton.Text = busy ? "中止" : "キャプチャー";
        _urlBox.ReadOnly = busy;
        foreach (var (box, _) in _sizeBoxes) box.Enabled = !busy;
        UseWaitCursor = false;
    }

    private void SetStatus(string text) => _status.Text = text;

    private void OpenFolder(string? selectFile)
    {
        try
        {
            if (selectFile != null)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{selectFile}\"") { UseShellExecute = true });
                return;
            }
            string dir = _config.ResolveSaveDirectory();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"フォルダを開けませんでした。\n\n{ex.Message}", "webcap", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 撮影中に閉じられたら中止を待ってから閉じる
        if (_cts != null)
        {
            _closeRequested = true;
            _cts.Cancel();
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }
}
