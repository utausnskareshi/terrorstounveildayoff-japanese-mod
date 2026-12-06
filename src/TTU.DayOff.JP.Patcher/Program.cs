using System.Reflection;

namespace TTU.DayOff.JP.Patcher;

internal enum AutoAction
{
    None,
    Apply,
    Restore,
}

internal sealed class Options
{
    public string? GameDir { get; private set; }
    public AutoAction Action { get; private set; }
    public bool Elevated { get; private set; }
    /// <summary>Build check: exit code 0 when the embedded payload is present and every file matches its SHA-256 (no UI).</summary>
    public bool CheckPayload { get; private set; }

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--game-dir" when i + 1 < args.Length:
                    o.GameDir = args[++i];
                    break;
                case "--apply":
                    o.Action = AutoAction.Apply;
                    break;
                case "--restore":
                    o.Action = AutoAction.Restore;
                    break;
                case "--elevated":
                    o.Elevated = true;
                    break;
                case "--check-payload":
                    o.CheckPayload = true;
                    break;
            }
        }
        return o;
    }
}

internal static class AppInfo
{
    public const string Title = "Terrors to Unveil - Day Off 日本語化パッチ";

    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
            int plus = v.IndexOf('+');
            return plus >= 0 ? v.Substring(0, plus) : v;
        }
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var options = Options.Parse(args);
        if (options.CheckPayload)
        {
            try
            {
                using var p = Payload.OpenEmbedded();
                if (p == null) return 3;
                p.VerifyEntries();
                return 0;
            }
            catch (Exception)
            {
                return 3;
            }
        }

        ApplicationConfiguration.Initialize();
        // Unexpected errors while the window is open: a message instead of the raw .NET crash dialog.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ShowUnexpectedError(e.Exception);

        Mutex mutex;
        try
        {
            // Global: one instance per PC. Windows users switched to while an instance runs share the game folder.
            mutex = new Mutex(false, @"Global\TTU_DayOff_JP_Patcher");
        }
        catch (UnauthorizedAccessException)
        {
            // Created by an instance that runs as administrator or as another Windows user: it is running.
            return AlreadyRunning();
        }
        using (mutex)
        {
            bool owned;
            try
            {
                // After asking for administrator rights the first window may still be closing.
                owned = mutex.WaitOne(options.Elevated ? TimeSpan.FromSeconds(15) : TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                owned = true;
            }
            if (!owned) return AlreadyRunning();

            try
            {
                return Run(options);
            }
            catch (Exception e)
            {
                ShowUnexpectedError(e);
                return 4;
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private static int Run(Options options)
    {
        var game = GameLocator.Find(options.GameDir);
        if (game == null)
        {
            string message = string.IsNullOrWhiteSpace(options.GameDir)
                ? "Terrors to Unveil - Day Off（Steam 版）が見つかりませんでした。\n\n" +
                  "Steam でゲームをインストールしてから、\nもう一度このツールを起動してください。\n"
                // Passed by the elevated relaunch. An administrator may not see the folder: drive letters made by SUBST
                // or a network mapping belong to the player's logon.
                : "指定されたフォルダにゲームが見つかりませんでした。\n" + options.GameDir.Trim().Trim('"') + "\n\n" +
                  "管理者として起動し直した場合は、ネットワークドライブや subst で作ったドライブが\n管理者からは見えないことがあります。\n";
            MessageBox.Show(message + "このツールを終了します。", AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        Payload? payload;
        try
        {
            payload = Payload.OpenEmbedded();
        }
        catch (Exception e)
        {
            MessageBox.Show("パッチのデータが壊れています。\n配布ページからダウンロードし直してください。\n\n詳細: " + e.Message,
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }
        if (payload == null)
        {
            MessageBox.Show("このツールにはパッチのデータが含まれていません\n（開発用のビルドです）。\n配布用 zip に入っている exe を使ってください。",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        if (Environment.IsPrivilegedProcess)
        {
            // As administrator, junctions created by non-administrators are not followed from here on (Windows'
            // RedirectionGuard, where available): a junction swapped into the game folder while the tool works cannot
            // redirect its writes. The game folder is used by its final path, so that a link the player made on its way
            // still works.
            game = game with { Directory = GameLocator.FinalPath(game.Directory) };
            NativeMethods.EnableRedirectionGuard();
        }
        using (payload)
        {
            Application.Run(new MainForm(game, payload, options));
        }
        return 0;
    }

    private static int AlreadyRunning()
    {
        MessageBox.Show("日本語化パッチはすでに起動しています。\n（ほかの Windows ユーザーが起動している場合もあります。）", AppInfo.Title,
            MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 1;
    }

    private static void ShowUnexpectedError(Exception e)
    {
        MessageBox.Show("予期しないエラーが発生しました。\n\n詳細: " + e.Message, AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
