using System.Runtime.InteropServices;

namespace Webcap;

internal static class Program
{
    private const string AppName = "webcap";

    private const string Usage =
        "使い方: webcap.exe [URL ...] [--sizes S,M,L]\n\n" +
        "  URL           : キャプチャーするページ (複数指定可)。省略すると入力画面が開きます\n" +
        "  --sizes, -s   : 撮るサイズ。設定ファイル widths のキーか幅の数値をカンマ区切りで指定\n" +
        "                  (省略時は widths のすべて)\n\n" +
        "URL を指定した場合は撮影後に自動で終了し、保存したファイルをコンソールに出力します。\n" +
        "終了コード: 0 = すべて成功, 1 = 失敗あり, 2 = 引数・設定のエラー";

    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool cli = args.Length > 0;
        if (cli) AttachParentConsole();

        try
        {
            AppConfig config = AppConfig.Load();
            var urls = new List<Uri>();
            string? sizeSpec = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string opt = a.StartsWith("--", StringComparison.Ordinal) || (a.StartsWith('-') && a.Length == 2) || a is "/?" or "/h"
                    ? a.TrimStart('-', '/').ToLowerInvariant()
                    : "";
                switch (opt)
                {
                    case "h" or "help" or "?":
                        Report(Usage, error: false);
                        return 0;
                    case "s" or "sizes" or "size":
                        if (i + 1 >= args.Length) throw new ConfigException($"{a} の後にサイズを指定してください。\n\n{Usage}");
                        sizeSpec = args[++i];
                        break;
                    case "":
                        if (!MainForm.TryParseUrl(a, out Uri? url))
                            throw new ConfigException($"URL が正しくありません: {a}\n\n{Usage}");
                        urls.Add(url);
                        break;
                    default:
                        throw new ConfigException($"不明なオプションです: {a}\n\n{Usage}");
                }
            }
            if (cli && urls.Count == 0)
                throw new ConfigException($"URL を指定してください。\n\n{Usage}");

            var sizes = config.SelectWidths(sizeSpec);
            using var form = new MainForm(config, urls.Count > 0 ? urls : null, sizes);
            Application.Run(form);

            if (urls.Count > 0)
            {
                foreach (string m in form.Messages) Console.WriteLine(m);
                return form.FailureCount > 0 ? 1 : 0;
            }
            return 0;
        }
        catch (ConfigException ex)
        {
            Report(ex.Message, error: true);
            return 2;
        }
        catch (Exception ex)
        {
            Report($"エラーが発生しました。\n\n{ex.Message}", error: true);
            return 1;
        }
    }

    /// <summary>コンソールから起動されていればそこへ、そうでなければダイアログで知らせる</summary>
    private static void Report(string message, bool error)
    {
        if (s_hasConsole)
        {
            (error ? Console.Error : Console.Out).WriteLine(message);
            return;
        }
        MessageBox.Show(message, AppName, MessageBoxButtons.OK, error ? MessageBoxIcon.Error : MessageBoxIcon.Information);
    }

    private static bool s_hasConsole;

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private static void AttachParentConsole()
    {
        // WinExe なので、コマンドプロンプト等から起動されたときだけ親のコンソールに出力する。
        // リダイレクトされている場合 (webcap url > log.txt) は既に標準出力が有効
        bool redirected = Console.IsOutputRedirected;
        s_hasConsole = AttachConsole(-1) || redirected;
        if (s_hasConsole && !redirected)
            Console.WriteLine(); // プロンプトの行に続けて出力されないように改行
    }
}
