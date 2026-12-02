using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace Webcap;

internal sealed class CaptureException(string message) : Exception(message);

internal sealed record CaptureResult(string SizeKey, int Width, string? Path, int ImageWidth, int ImageHeight, string? Note);

/// <summary>WebView2 (Edge) の DevTools Protocol を使ってページを指定幅でキャプチャーする</summary>
internal sealed class PageCapturer(CoreWebView2 core, AppConfig config)
{
    // 遅延読み込みを発火させるためページ末尾まで少しずつスクロールし、画像とフォントの読み込みを待つ
    private const string PrepareScript = """
        (async (doScroll) => {
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const deadline = Date.now() + 20000;
          if (doScroll) {
            const step = Math.max(200, Math.floor(window.innerHeight * 0.8));
            for (let y = 0; Date.now() < deadline; y += step) {
              const h = Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0);
              if (y >= h) break;
              window.scrollTo(0, y);
              await sleep(120);
            }
            window.scrollTo(0, 0);
            await sleep(200);
          }
          const pending = Array.from(document.images).filter(i => !i.complete);
          await Promise.race([
            Promise.all(pending.map(i => new Promise(r => { i.addEventListener('load', r); i.addEventListener('error', r); }))),
            sleep(Math.max(0, Math.min(8000, deadline - Date.now()))),
          ]);
          if (document.fonts && document.fonts.ready) await Promise.race([document.fonts.ready, sleep(3000)]);
          window.scrollTo(0, 0);
          return true;
        })
        """;

    private static readonly JsonSerializerOptions CdpJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public async Task<CaptureResult> CaptureAsync(Uri url, string sizeKey, int width, DateTime timestamp,
        Action<string> progress, CancellationToken ct)
    {
        string label = $"{sizeKey} ({width}px)";
        string? note = null;

        // 前のページの状態 (同一 URL のページ内遷移扱いなど) を持ち越さないよう一度空ページにする
        await NavigateAsync("about:blank", ct);

        await CdpAsync("Emulation.setDeviceMetricsOverride", new
        {
            width,
            height = config.ViewportHeight,
            deviceScaleFactor = config.DeviceScaleFactor,
            mobile = false,
        });
        await CdpAsync("Emulation.setScrollbarsHidden", new { hidden = true });

        progress($"{label}: 読み込み中…");
        var nav = await NavigateAsync(url.AbsoluteUri, ct);
        if (nav == null)
        {
            note = "読み込みがタイムアウトしたため、その時点の状態で撮影しました";
        }
        else if (!nav.IsSuccess)
        {
            if (nav.HttpStatusCode == 0)
                throw new CaptureException($"ページを読み込めませんでした ({nav.WebErrorStatus})");
            note = $"HTTP {nav.HttpStatusCode}";
        }

        progress($"{label}: 描画を待っています…");
        await EvaluateAsync($"({PrepareScript})({(config.ScrollForLazyLoad ? "true" : "false")})", ct);
        if (config.WaitAfterLoadMs > 0)
            await Task.Delay(config.WaitAfterLoadMs, ct);

        int height = config.ViewportHeight;
        if (config.FullPage)
        {
            int contentHeight = await GetContentHeightAsync();
            height = Math.Max(1, contentHeight);
            if (height > config.MaxHeight)
            {
                note = Join(note, $"高さ {height}px を maxHeight ({config.MaxHeight}px) で切り詰めました");
                height = config.MaxHeight;
            }
        }

        progress($"{label}: 撮影中…");
        object shotParams = config.IsJpeg
            ? new { format = "jpeg", quality = config.JpegQuality, captureBeyondViewport = true, fromSurface = true, clip = Clip(width, height) }
            : new { format = "png", captureBeyondViewport = true, fromSurface = true, clip = Clip(width, height) };
        JsonNode? shot = await WithTimeout(CdpAsync("Page.captureScreenshot", shotParams), TimeSpan.FromSeconds(120), ct);
        string data = shot?["data"]?.GetValue<string>()
            ?? throw new CaptureException("画像を取得できませんでした");
        byte[] bytes = Convert.FromBase64String(data);

        string path = config.BuildOutputPath(timestamp, url, sizeKey, width);
        await File.WriteAllBytesAsync(path, bytes, CancellationToken.None);

        int scale(int v) => (int)Math.Round(v * config.DeviceScaleFactor);
        return new CaptureResult(sizeKey, width, path, scale(width), scale(height), note);
    }

    /// <summary>キャプチャー用の画面設定を解除してプレビューを通常表示に戻す</summary>
    public async Task ResetEmulationAsync()
    {
        try
        {
            await CdpAsync("Emulation.clearDeviceMetricsOverride", new { });
            await CdpAsync("Emulation.setScrollbarsHidden", new { hidden = false });
        }
        catch { }
    }

    private static object Clip(int width, int height) => new { x = 0, y = 0, width, height, scale = 1 };

    private static string? Join(string? a, string b) => a == null ? b : $"{a} / {b}";

    /// <summary>ナビゲーション完了を待つ。タイムアウト時は読み込みを止めて null を返す</summary>
    private async Task<CoreWebView2NavigationCompletedEventArgs?> NavigateAsync(string url, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e) => tcs.TrySetResult(e);
        core.NavigationCompleted += OnCompleted;
        try
        {
            core.Navigate(url);
            Task timeout = Task.Delay(TimeSpan.FromSeconds(config.TimeoutSeconds), ct);
            Task done = await Task.WhenAny(tcs.Task, timeout);
            if (ct.IsCancellationRequested)
            {
                core.Stop();
                ct.ThrowIfCancellationRequested();
            }
            if (done != tcs.Task)
            {
                core.Stop();
                return null;
            }
            return tcs.Task.Result;
        }
        finally
        {
            core.NavigationCompleted -= OnCompleted;
        }
    }

    private async Task<int> GetContentHeightAsync()
    {
        JsonNode? m = await CdpAsync("Page.getLayoutMetrics", new { });
        JsonNode? size = m?["cssContentSize"] ?? m?["contentSize"];
        double h = size?["height"]?.GetValue<double>() ?? config.ViewportHeight;
        return (int)Math.Ceiling(h);
    }

    private async Task EvaluateAsync(string expression, CancellationToken ct)
    {
        JsonNode? r = await WithTimeout(
            CdpAsync("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true }),
            TimeSpan.FromSeconds(40), ct, throwOnTimeout: false);
        // ページ側のスクリプトエラーは撮影の妨げにならないので無視する
        _ = r?["exceptionDetails"];
    }

    private async Task<JsonNode?> CdpAsync(string method, object parameters)
    {
        string json = await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters, CdpJson));
        return JsonNode.Parse(json);
    }

    private static async Task<T?> WithTimeout<T>(Task<T> task, TimeSpan timeout, CancellationToken ct, bool throwOnTimeout = true)
    {
        Task done = await Task.WhenAny(task, Task.Delay(timeout, ct));
        ct.ThrowIfCancellationRequested();
        if (done == task) return await task;
        if (throwOnTimeout)
            throw new CaptureException("ブラウザーからの応答がタイムアウトしました (ウインドウを最小化すると撮影できないことがあります)");
        return default;
    }
}
